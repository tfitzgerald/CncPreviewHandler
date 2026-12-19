using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace CncPreviewHandler.Parser
{
    /// <summary>
    /// Reader for Prusa "binary G-code" (.bgcode) files.
    /// Spec: https://github.com/prusa3d/libbgcode/blob/main/doc/specifications.md
    ///
    /// Layout: 10-byte file header ("GCDE", version, checksum type) followed by blocks.
    /// Each block = header (type, compression, uncompressed size [, compressed size])
    ///              + parameters + data + optional CRC32.
    /// G-code blocks are Heatshrink/Deflate compressed and MeatPack encoded.
    /// Everything is little-endian. Never throws on bad data: it just stops early.
    /// </summary>
    public static class BGCodeReader
    {
        const int  FileHeaderSize  = 10;
        const int  MaxBlockBytes   = 64 * 1024 * 1024;   // sanity cap per block (real blocks are ~64 KB)

        const int  TypeFileMetadata    = 0;
        const int  TypeGCode           = 1;
        const int  TypePrinterMetadata = 3;
        const int  TypePrintMetadata   = 4;
        const int  TypeThumbnail       = 5;

        static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        // ── Detection ────────────────────────────────────────────────────────

        /// <summary>True if the file is a .bgcode (by extension, or by the "GCDE" magic number).</summary>
        public static bool IsBGCode(string path)
        {
            try
            {
                if (path.EndsWith(".bgcode", StringComparison.OrdinalIgnoreCase)) return true;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var m = new byte[4];
                    return fs.Read(m, 0, 4) == 4 && m[0] == 'G' && m[1] == 'C' && m[2] == 'D' && m[3] == 'E';
                }
            }
            catch { return false; }
        }

        // ── Public API ───────────────────────────────────────────────────────

        /// <summary>Decodes all G-code blocks and yields the text one line at a time.</summary>
        public static IEnumerable<string> ReadGCodeLines(string path)
        {
            using (var br = new BlockReader(path))
            {
                if (!br.Open()) yield break;

                string carry = "";
                while (br.Next())
                {
                    if (br.Type != TypeGCode) { br.SkipPayload(); continue; }

                    byte[] payload = br.ReadPayload();
                    if (payload == null) yield break;

                    string text;
                    if (!TryDecodeGCodeBlock(br, payload, out text)) yield break;

                    // Lines should never span blocks, but be robust if one does.
                    if (carry.Length > 0) { text = carry + text; carry = ""; }

                    int start = 0;
                    while (true)
                    {
                        int nl = text.IndexOf('\n', start);
                        if (nl < 0) break;
                        int end = nl;
                        if (end > start && text[end - 1] == '\r') end--;
                        yield return text.Substring(start, end - start);
                        start = nl + 1;
                    }
                    if (start < text.Length) carry = text.Substring(start);
                }
                if (carry.Length > 0) yield return carry;
            }
        }

        /// <summary>Key/value metadata (Producer, printer_model, filament_type, ...). Empty on failure.</summary>
        public static Dictionary<string, string> ReadMetadata(string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var br = new BlockReader(path))
                {
                    if (!br.Open()) return dict;
                    while (br.Next())
                    {
                        if (br.Type == TypeGCode) break;                       // metadata always precedes G-code
                        bool wanted = br.Type == TypeFileMetadata || br.Type == TypePrinterMetadata ||
                                      br.Type == TypePrintMetadata;
                        if (!wanted || br.CompressedSize > 1024 * 1024) { br.SkipPayload(); continue; }

                        byte[] payload = br.ReadPayload();
                        if (payload == null) break;
                        byte[] raw = Decompress(payload, br.Compression, br.UncompressedSize);
                        if (raw == null) continue;

                        foreach (var line in Encoding.UTF8.GetString(raw).Split('\n'))
                        {
                            int eq = line.IndexOf('=');
                            if (eq <= 0) continue;
                            dict[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                        }
                    }
                }
            }
            catch { }
            return dict;
        }

        /// <summary>Short human-readable description, e.g. "PrusaSlicer 2.8.1 (binary G-code)".</summary>
        public static string Describe(string path)
        {
            var md = ReadMetadata(path);
            string producer;
            return md.TryGetValue("Producer", out producer) && producer.Length > 0
                ? producer + " (binary G-code)"
                : "Binary G-code";
        }

        // ── Block decoding ───────────────────────────────────────────────────

        static bool TryDecodeGCodeBlock(BlockReader br, byte[] payload, out string text)
        {
            text = null;
            try
            {
                byte[] raw = Decompress(payload, br.Compression, br.UncompressedSize);
                if (raw == null) return false;

                int encoding = br.Params.Length >= 2 ? (br.Params[0] | (br.Params[1] << 8)) : 0;
                if (encoding == 1 || encoding == 2)            // 1 = MeatPack, 2 = MeatPack keeping comment lines
                    raw = new MeatPackDecoder().Decode(raw);
                else if (encoding != 0)
                    return false;                              // unknown encoding

                text = Latin1.GetString(raw);
                return true;
            }
            catch { return false; }
        }

        static byte[] Decompress(byte[] data, int compression, int uncompressedSize)
        {
            try
            {
                switch (compression)
                {
                    case 0: return data;
                    case 1: return Inflate(data, uncompressedSize);
                    case 2: return Heatshrink.Decode(data, 11, 4, uncompressedSize);
                    case 3: return Heatshrink.Decode(data, 12, 4, uncompressedSize);
                    default: return null;
                }
            }
            catch { return null; }
        }

        /// <summary>zlib stream (RFC 1950): skip the 2-byte header, then raw Deflate.</summary>
        static byte[] Inflate(byte[] data, int expected)
        {
            int skip = 0;
            if (data.Length > 2 && (data[0] & 0x0F) == 8 && ((data[0] << 8) | data[1]) % 31 == 0) skip = 2;

            using (var input = new MemoryStream(data, skip, data.Length - skip))
            using (var ds = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream(expected > 0 ? expected : 1 << 16))
            {
                var buf = new byte[1 << 16];
                int n;
                while ((n = ds.Read(buf, 0, buf.Length)) > 0)
                {
                    output.Write(buf, 0, n);
                    if (output.Length > MaxBlockBytes) return null;
                }
                return output.ToArray();
            }
        }

        // ── Block header walker ──────────────────────────────────────────────

        sealed class BlockReader : IDisposable
        {
            readonly string _path;
            FileStream _fs;
            int _checksumSize;

            public int    Type, Compression, UncompressedSize, CompressedSize;
            public byte[] Params = new byte[0];

            public BlockReader(string path) { _path = path; }

            public bool Open()
            {
                _fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
                var h = ReadExact(FileHeaderSize);
                if (h == null || h[0] != 'G' || h[1] != 'C' || h[2] != 'D' || h[3] != 'E') return false;
                int checksumType = h[8] | (h[9] << 8);
                _checksumSize = checksumType == 1 ? 4 : 0;       // 0 = none, 1 = CRC32
                return true;
            }

            /// <summary>Reads the next block header + parameters. False at end of file / on corrupt data.</summary>
            public bool Next()
            {
                var bh = ReadExact(8);
                if (bh == null) return false;

                Type             = bh[0] | (bh[1] << 8);
                Compression      = bh[2] | (bh[3] << 8);
                long usz         = U32(bh, 4);
                long csz         = usz;
                if (Compression != 0)
                {
                    var cz = ReadExact(4);
                    if (cz == null) return false;
                    csz = U32(cz, 0);
                }
                if (usz > MaxBlockBytes || csz > MaxBlockBytes) return false;
                UncompressedSize = (int)usz;
                CompressedSize   = (int)csz;

                int paramSize = Type == TypeThumbnail ? 6 : 2;
                Params = ReadExact(paramSize);
                return Params != null;
            }

            /// <summary>Reads this block's data and skips its checksum.</summary>
            public byte[] ReadPayload()
            {
                var data = ReadExact(CompressedSize);
                if (data == null) return null;
                if (_checksumSize > 0 && ReadExact(_checksumSize) == null) return null;
                return data;
            }

            public void SkipPayload()
            {
                _fs.Seek((long)CompressedSize + _checksumSize, SeekOrigin.Current);
            }

            byte[] ReadExact(int count)
            {
                var buf = new byte[count];
                int got = 0;
                while (got < count)
                {
                    int n = _fs.Read(buf, got, count - got);
                    if (n <= 0) return null;
                    got += n;
                }
                return buf;
            }

            static long U32(byte[] b, int o)
            {
                return (long)b[o] | ((long)b[o + 1] << 8) | ((long)b[o + 2] << 16) | ((long)b[o + 3] << 24);
            }

            public void Dispose() { if (_fs != null) { _fs.Dispose(); _fs = null; } }
        }

        // ── Heatshrink (LZSS) decoder ────────────────────────────────────────

        /// <summary>
        /// Heatshrink decompressor. Bit stream is MSB-first:
        ///   1 + 8 bits           = literal byte
        ///   0 + W bits + L bits  = back-reference (offset = W-bits value + 1, count = L-bits value + 1)
        /// </summary>
        static class Heatshrink
        {
            public static byte[] Decode(byte[] src, int windowBits, int lookaheadBits, int outSize)
            {
                var dst = new byte[outSize];
                int o = 0;
                long pos = 0, total = (long)src.Length * 8;

                while (o < outSize)
                {
                    if (pos + 1 > total) break;
                    int tag = Bits(src, pos, 1); pos += 1;

                    if (tag == 1)
                    {
                        if (pos + 8 > total) break;
                        dst[o++] = (byte)Bits(src, pos, 8); pos += 8;
                    }
                    else
                    {
                        if (pos + windowBits + lookaheadBits > total) break;
                        int offset = Bits(src, pos, windowBits) + 1;    pos += windowBits;
                        int count  = Bits(src, pos, lookaheadBits) + 1; pos += lookaheadBits;
                        for (int k = 0; k < count && o < outSize; k++)
                        {
                            dst[o] = o - offset >= 0 ? dst[o - offset] : (byte)0;
                            o++;
                        }
                    }
                }
                if (o != outSize)
                {
                    var trimmed = new byte[o];
                    Buffer.BlockCopy(dst, 0, trimmed, 0, o);
                    return trimmed;
                }
                return dst;
            }

            /// <summary>Reads n (1..16) bits MSB-first starting at bit position pos.</summary>
            static int Bits(byte[] d, long pos, int n)
            {
                int i = (int)(pos >> 3), off = (int)(pos & 7);
                uint acc = (uint)d[i] << 16;
                if (i + 1 < d.Length) acc |= (uint)d[i + 1] << 8;
                if (i + 2 < d.Length) acc |= d[i + 2];
                return (int)((acc >> (24 - off - n)) & ((1u << n) - 1));
            }
        }

        // ── MeatPack decoder ─────────────────────────────────────────────────

        /// <summary>
        /// MeatPack: packs two characters per byte using a 4-bit table (0-9 . space \n G X);
        /// nibble 0xF means "the real character follows as a full byte".
        /// Two 0xFF bytes + command byte switch packing on/off and the no-spaces mode.
        /// Faithful port of libbgcode's MeatPack::unbinarize (including its space re-insertion
        /// before G0..G3 parameters and its collapsing of blank lines).
        /// </summary>
        sealed class MeatPackDecoder
        {
            const byte CmdEnablePacking   = 251;
            const byte CmdDisablePacking  = 250;
            const byte CmdResetAll        = 249;
            const byte CmdEnableNoSpaces  = 247;
            const byte CmdDisableNoSpaces = 246;

            byte[] _dst;
            int    _n;
            bool   _unpack, _noSpaces, _cmdActive, _addSpace;
            int    _cmdCount, _fullQueue;
            byte   _charBuf;

            public byte[] Decode(byte[] src)
            {
                _dst = new byte[Math.Max(64, src.Length * 2)];
                _n = 0;

                foreach (byte c in src)
                {
                    if (c == 0xFF)
                    {
                        if (_cmdCount > 0) { _cmdActive = true; _cmdCount = 0; }
                        else _cmdCount++;
                        continue;
                    }

                    if (_cmdActive) { Command(c); _cmdActive = false; continue; }

                    if (_cmdCount > 0) { Rx(0xFF); _cmdCount = 0; }
                    Rx(c);
                }

                var result = new byte[_n];
                Buffer.BlockCopy(_dst, 0, result, 0, _n);
                return result;
            }

            void Command(byte c)
            {
                switch (c)
                {
                    case CmdEnablePacking:   _unpack = true;   break;
                    case CmdDisablePacking:  _unpack = false;  break;
                    case CmdResetAll:        _unpack = false;  break;
                    case CmdEnableNoSpaces:  _noSpaces = true; break;
                    case CmdDisableNoSpaces: _noSpaces = false; break;
                }
            }

            void Rx(byte c)
            {
                if (!_unpack) { Out(c); return; }

                if (_fullQueue > 0)
                {
                    Out(c);
                    if (_charBuf > 0) { Out(_charBuf); _charBuf = 0; }
                    _fullQueue--;
                    return;
                }

                bool firstLiteral  = (c & 0x0F) == 0x0F;
                bool secondLiteral = (c & 0xF0) == 0xF0;
                byte c0 = firstLiteral  ? (byte)0 : Table(c & 0x0F);
                byte c1 = secondLiteral ? (byte)0 : Table((c >> 4) & 0x0F);

                if (firstLiteral)
                {
                    _fullQueue++;
                    if (secondLiteral) _fullQueue++;
                    else _charBuf = c1;
                }
                else
                {
                    Out(c0);
                    if (c0 != (byte)'\n')
                    {
                        if (secondLiteral) _fullQueue++;
                        else Out(c1);
                    }
                }
            }

            byte Table(int nibble)
            {
                switch (nibble)
                {
                    case 10: return (byte)'.';
                    case 11: return _noSpaces ? (byte)'E' : (byte)' ';
                    case 12: return (byte)'\n';
                    case 13: return (byte)'G';
                    case 14: return (byte)'X';
                    default: return nibble < 10 ? (byte)('0' + nibble) : (byte)0;
                }
            }

            static bool IsGLineParameter(byte c)
            {
                switch ((char)c)
                {
                    case 'X': case 'Y': case 'Z': case 'E': case 'F':
                    case 'I': case 'J': case 'R': case 'S': case 'G':
                    case 'P': case 'W': case 'H': case 'C': case 'A':
                        return true;
                }
                return false;
            }

            /// <summary>Appends one decoded char, re-inserting spaces the encoder removed and collapsing blank lines.</summary>
            void Out(byte c)
            {
                bool newLine = false;
                if (c == (byte)'G' && (_n == 0 || _dst[_n - 1] == (byte)'\n')) { _addSpace = true; newLine = true; }
                else if (c == (byte)'\n' || c == (byte)' ') _addSpace = false;

                if (!newLine && _addSpace && IsGLineParameter(c)) Put((byte)' ');

                if (c != (byte)'\n' || _n == 0 || _dst[_n - 1] != (byte)'\n') Put(c);
            }

            void Put(byte c)
            {
                if (_n == _dst.Length) Array.Resize(ref _dst, _dst.Length * 2);
                _dst[_n++] = c;
            }
        }
    }
}

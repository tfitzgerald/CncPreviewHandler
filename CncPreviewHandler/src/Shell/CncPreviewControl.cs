using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using CncPreviewHandler.Diagnostics;
using CncPreviewHandler.Parser;
using SharpShell.SharpPreviewHandler;

namespace CncPreviewHandler.Shell
{
    public class CncPreviewControl : PreviewHandlerControl
    {
        private Label _lbl;

        public CncPreviewControl(string filePath)
        {
            BackColor = Color.FromArgb(20, 20, 20);
            _lbl = new Label
            {
                Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleCenter,
                ForeColor=Color.FromArgb(160,160,160), BackColor=Color.FromArgb(20,20,20),
                Font=new Font("Segoe UI",11f),
                Text= string.IsNullOrEmpty(filePath) ? "No file path received from Explorer"
                                                     : "Parsing toolpath\u2026"
            };
            Controls.Add(_lbl);
            if (string.IsNullOrEmpty(filePath)) { Diag.Warn("empty path"); return; }
            var _ = Handle;
            Task.Run(() => ParsePipeline(filePath));
        }

        private void ParsePipeline(string filePath)
        {
            List<ToolpathSegment> segs=null; string error=null, dialect=null; bool truncated=false;
            var t0=Environment.TickCount;
            try
            {
                Diag.Info($"Parse start: {filePath}");
                try
                {
                    var attr=File.GetAttributes(filePath);
                    if ((attr & FileAttributes.ReparsePoint)!=0 || (attr & FileAttributes.Offline)!=0)
                    {
                        SafeInvoke(()=>{ _lbl.ForeColor=Color.FromArgb(255,200,0);
                            _lbl.Text="File is OneDrive cloud-only and not accessible from the preview pane.\r\n\r\n"+
                                      "Right-click the file in Explorer and select\r\n\u201cAlways keep on this device\u201d, then try again."; });
                        return;
                    }
                }
                catch (Exception ex) { Diag.Warn("attr check: "+ex.Message); }

                try { dialect=DialectDetector.Detect(filePath); } catch { }
                SafeInvoke(()=> _lbl.Text="Parsing toolpath\u2026");
                var parser=new GCodeParser(); segs=parser.Parse(filePath); truncated=parser.Truncated;
                Diag.Info($"  parsed {segs?.Count ?? 0} segs in {Environment.TickCount-t0} ms");
            }
            catch (Exception ex) { error=ex.Message; Diag.Error("parse threw", ex); }

            var cs=segs; var cd=dialect; var ce=error; var ct=truncated;
            SafeInvoke(()=>
            {
                try
                {
                    if (ce!=null){ _lbl.ForeColor=Color.OrangeRed; _lbl.Text="Error: "+ce; return; }
                    if (cs==null||cs.Count==0){ _lbl.ForeColor=Color.OrangeRed; _lbl.Text="No toolpath moves found"; return; }
                    Controls.Clear();
                    var vp=new ToolpathViewport(cs, filePath, cd, ct){ Dock=DockStyle.Fill };
                    Controls.Add(vp); vp.Focus();
                    Diag.Info("Viewport mounted");
                }
                catch (Exception ex){ Diag.Error("mount failed", ex); }
            });
        }

        private void SafeInvoke(Action a)
        { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); }
          catch (Exception ex){ Diag.Warn("SafeInvoke: "+ex.Message); } }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace SoftXFido.WebHost
{
    internal static class Program
    {
        public static string HostRoot;
        public static string KeysDir;
        public static string DownloadsDir;
        public static string OutputDir;
        public static string BinDir;
        public static string StaticDir;
        public static string SessionToken;
        public static int Port = 8765;
        public static bool HasEmbeddedPicotool = false;

        private static HttpListener _listener;
        private static ManualResetEvent _shutdownEvent = new ManualResetEvent(false);
        private static ApplicationContext _appCtx;
        private static NotifyIcon _trayIcon;
        private static bool _forceDevStatic = false;
        private static IntPtr _trayIconHandle = IntPtr.Zero;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls;
            try { SetProcessDPIAware(); } catch { }

            bool openBrowser = true;
            bool useTray = true;
            string customRoot = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[++i], out p) && p > 0 && p <= 65535) Port = p;
                }
                else if (args[i] == "--root" && i + 1 < args.Length)
                {
                    customRoot = args[++i];
                }
                else if (args[i] == "--no-browser")
                {
                    openBrowser = false;
                }
                else if (args[i] == "--no-tray" || args[i] == "--headless")
                {
                    useTray = false;
                }
                else if (args[i] == "--dev")
                {
                    _forceDevStatic = true;
                }
            }

            string prefix = string.Format("http://127.0.0.1:{0}/", Port);

            // If another SoftX-FIDO Studio instance is already listening on this port, open its URL cleanly.
            if (TryPingRunningHost(prefix))
            {
                if (openBrowser) OpenUrl(prefix);
                return 0;
            }

            HostRoot = ResolveHostRoot(customRoot);
            KeysDir = Path.Combine(HostRoot, "keys");
            DownloadsDir = Path.Combine(HostRoot, "downloads");
            OutputDir = Path.Combine(HostRoot, "output");
            BinDir = Path.Combine(HostRoot, "bin");
            StaticDir = Path.Combine(HostRoot, "static");

            Directory.CreateDirectory(KeysDir);
            Directory.CreateDirectory(DownloadsDir);
            Directory.CreateDirectory(OutputDir);
            Directory.CreateDirectory(BinDir);

            EnsureEmbeddedPicotoolExtracted();

            byte[] tokBytes = new byte[24];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(tokBytes);
            }
            SessionToken = BytesToHex(tokBytes);

            _listener = new HttpListener();
            _listener.Prefixes.Add(prefix);
            try
            {
                _listener.Start();
            }
            catch (Exception ex)
            {
                string msg = "无法绑定本地监听端口 " + prefix + "\n\n" + ex.Message;
                if (useTray && Environment.UserInteractive)
                    MessageBox.Show(msg, "SoftX-FIDO Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else
                    Console.Error.WriteLine("Failed to bind " + prefix + ": " + ex.Message);
                return 1;
            }

            Console.WriteLine("SoftX-FIDO Studio listening on " + prefix);
            Console.WriteLine("Root: " + HostRoot);

            Thread acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();

            if (openBrowser) OpenUrl(prefix);

            if (useTray && Environment.UserInteractive)
            {
                RunTrayLoop(prefix);
            }
            else
            {
                _shutdownEvent.WaitOne();
            }
            return 0;
        }

        private static void AcceptLoop()
        {
            while (_listener != null && _listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(delegate { HandleRequest(ctx); });
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Accept error: " + ex.Message);
                }
            }
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
        }

        private static bool TryPingRunningHost(string prefix)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(prefix + "api/session");
                req.Method = "GET";
                req.Timeout = 500;
                req.ReadWriteTimeout = 500;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string body = sr.ReadToEnd();
                    return resp.StatusCode == HttpStatusCode.OK && body.IndexOf("\"token\"", StringComparison.Ordinal) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private static Icon BuildTrayIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var path = new GraphicsPath())
                {
                    int r = 8;
                    path.AddArc(1, 1, r * 2, r * 2, 180, 90);
                    path.AddArc(31 - r * 2, 1, r * 2, r * 2, 270, 90);
                    path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90);
                    path.AddArc(1, 31 - r * 2, r * 2, r * 2, 90, 90);
                    path.CloseFigure();
                    using (var bg = new LinearGradientBrush(new Point(0, 0), new Point(32, 32),
                        Color.FromArgb(10, 132, 255), Color.FromArgb(0, 81, 179)))
                    {
                        g.FillPath(bg, path);
                    }
                }
                using (var pen = new Pen(Color.White, 2.2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawEllipse(pen, 10, 7, 12, 12);
                    g.DrawLine(pen, 16, 19, 16, 26);
                    g.DrawLine(pen, 16, 23, 20, 23);
                }
                _trayIconHandle = bmp.GetHicon();
                return Icon.FromHandle(_trayIconHandle);
            }
        }

        private static void RunTrayLoop(string prefix)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            _appCtx = new ApplicationContext();

            var menu = new ContextMenuStrip();
            var itemOpen = new ToolStripMenuItem("打开 SoftX-FIDO Studio 网页控制台");
            itemOpen.Font = new Font(itemOpen.Font, FontStyle.Bold);
            itemOpen.Click += delegate { OpenUrl(prefix); };

            var itemFolder = new ToolStripMenuItem("打开工作数据目录");
            itemFolder.Click += delegate
            {
                try { Process.Start("explorer.exe", HostRoot); } catch { }
            };

            var itemKeys = new ToolStripMenuItem("打开签名密钥目录 (keys)");
            itemKeys.Click += delegate
            {
                try { Process.Start("explorer.exe", KeysDir); } catch { }
            };

            var itemExit = new ToolStripMenuItem("退出 SoftX-FIDO Studio");
            itemExit.Click += delegate { PerformShutdown(); };

            menu.Items.Add(itemOpen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(itemFolder);
            menu.Items.Add(itemKeys);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(itemExit);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = BuildTrayIcon();
            _trayIcon.Text = "SoftX-FIDO Studio (" + prefix + ")";
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += delegate { OpenUrl(prefix); };

            try
            {
                Application.Run(_appCtx);
            }
            finally
            {
                CleanupTray();
            }
        }

        private static void CleanupTray()
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            if (_trayIconHandle != IntPtr.Zero)
            {
                try { DestroyIcon(_trayIconHandle); } catch { }
                _trayIconHandle = IntPtr.Zero;
            }
        }

        public static void TriggerShutdownAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(150);
                PerformShutdown();
            });
        }

        private static void PerformShutdown()
        {
            try { if (_listener != null) _listener.Stop(); } catch { }
            _shutdownEvent.Set();
            if (_appCtx != null)
            {
                try { _appCtx.ExitThread(); } catch { }
            }
        }

        private static void EnsureEmbeddedPicotoolExtracted()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            Stream res = asm.GetManifestResourceStream("RSK.picotool.zip");
            if (res == null) return;
            HasEmbeddedPicotool = true;
            using (res)
            {
                byte[] zipBytes;
                using (var ms = new MemoryStream())
                {
                    res.CopyTo(ms);
                    zipBytes = ms.ToArray();
                }
                string digest;
                using (var sha = SHA256.Create())
                {
                    digest = BytesToHex(sha.ComputeHash(zipBytes));
                }
                string marker = Path.Combine(BinDir, ".picotool-bundle.sha256");
                string picoPath = Path.Combine(BinDir, "picotool.exe");
                if (File.Exists(picoPath) && File.Exists(marker))
                {
                    string prev = File.ReadAllText(marker, Encoding.UTF8).Trim();
                    if (string.Equals(prev, digest, StringComparison.OrdinalIgnoreCase))
                        return;
                }

                string binRootFull = Path.GetFullPath(BinDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                using (var msZip = new MemoryStream(zipBytes))
                using (var za = new ZipArchive(msZip, ZipArchiveMode.Read))
                {
                    for (int i = 0; i < za.Entries.Count; i++)
                    {
                        ZipArchiveEntry entry = za.Entries[i];
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string dest = Path.GetFullPath(Path.Combine(BinDir, entry.Name));
                        if (!dest.StartsWith(binRootFull, StringComparison.OrdinalIgnoreCase)) continue;
                        entry.ExtractToFile(dest, true);
                    }
                }
                File.WriteAllText(marker, digest + "\n", new UTF8Encoding(false));
            }
        }

        private static bool LooksLikeWorkspaceDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            return Directory.Exists(Path.Combine(dir, "keys")) ||
                   Directory.Exists(Path.Combine(dir, "src")) ||
                   Directory.Exists(Path.Combine(dir, "static"));
        }

        private static string ResolveHostRoot(string customRoot)
        {
            if (!string.IsNullOrEmpty(customRoot))
                return Path.GetFullPath(customRoot);

            string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            if (LooksLikeWorkspaceDir(exeDir))
                return exeDir;

            DirectoryInfo par = Directory.GetParent(exeDir);
            if (par != null && LooksLikeWorkspaceDir(par.FullName))
                return par.FullName;

            string subWebHost = Path.Combine(exeDir, "web-host");
            if (LooksLikeWorkspaceDir(subWebHost))
                return subWebHost;

            string portable = Path.Combine(exeDir, "SoftX-FIDO-Data");
            if (Directory.Exists(portable))
                return portable;

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoftX-FIDO");
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse res = ctx.Response;
            try
            {
                string host = req.Headers["Host"] ?? "";
                if (!host.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                    !host.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    WriteJsonError(res, 403, "Forbidden Host header");
                    return;
                }

                string path = (req.Url != null ? req.Url.AbsolutePath : "/") ?? "/";
                if (req.HttpMethod == "GET" && (path == "/" || path == "/index.html"))
                {
                    ServeIndex(res);
                    return;
                }

                if (req.HttpMethod == "GET" && path == "/api/session")
                {
                    WriteJson(res, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "token", SessionToken },
                        { "port", Port }
                    });
                    return;
                }

                if (path.StartsWith("/api/output-download/", StringComparison.Ordinal))
                {
                    ServeDownloadFile(req, res, path.Substring("/api/output-download/".Length));
                    return;
                }

                if (!path.StartsWith("/api/", StringComparison.Ordinal))
                {
                    WriteJsonError(res, 404, "Not found");
                    return;
                }

                if (req.HttpMethod == "POST")
                {
                    string origin = req.Headers["Origin"];
                    if (!string.IsNullOrEmpty(origin) &&
                        !origin.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                        !origin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase))
                    {
                        WriteJsonError(res, 403, "Forbidden cross-origin POST");
                        return;
                    }
                    string tok = req.Headers["X-RSK-Token"] ?? "";
                    if (!FixedTimeEquals(tok, SessionToken))
                    {
                        WriteJsonError(res, 403, "Invalid session token (refresh page)");
                        return;
                    }
                }

                if (req.HttpMethod == "POST" && path == "/api/files/upload")
                {
                    object upRes = ReleaseClient.UploadLocalFile(req);
                    WriteJson(res, 200, upRes);
                    return;
                }

                Dictionary<string, object> body = req.HttpMethod == "POST" ? ReadJsonBody(req) : new Dictionary<string, object>();
                object result = ApiRouter.Dispatch(req.HttpMethod, path, req.QueryString, body);
                WriteJson(res, 200, result);
            }
            catch (UserErrorException uex)
            {
                WriteJsonError(res, uex.StatusCode, uex.Message);
            }
            catch (Exception ex)
            {
                WriteJsonError(res, 500, ex.Message);
            }
        }

        private static void ServeIndex(HttpListenerResponse res)
        {
            string diskFile = Path.Combine(StaticDir, "index.html");
            Assembly asm = Assembly.GetExecutingAssembly();
            bool hasEmbedded = asm.GetManifestResourceInfo("RSK.index.html") != null;

            bool useDisk = File.Exists(diskFile) && (!hasEmbedded || _forceDevStatic ||
                File.GetLastWriteTimeUtc(diskFile) > File.GetLastWriteTimeUtc(asm.Location));

            string html = null;
            if (useDisk)
            {
                html = File.ReadAllText(diskFile, Encoding.UTF8);
            }
            else if (hasEmbedded)
            {
                using (Stream s = asm.GetManifestResourceStream("RSK.index.html"))
                using (var sr = new StreamReader(s, Encoding.UTF8))
                    html = sr.ReadToEnd();
            }

            if (html == null)
            {
                WriteJsonError(res, 404, "index.html not found");
                return;
            }
            html = html.Replace("__RSK_SESSION_TOKEN__", SessionToken);
            byte[] data = Encoding.UTF8.GetBytes(html);
            res.StatusCode = 200;
            res.ContentType = "text/html; charset=utf-8";
            res.Headers["Cache-Control"] = "no-store";
            res.ContentLength64 = data.Length;
            res.OutputStream.Write(data, 0, data.Length);
            res.OutputStream.Close();
        }

        private static void ServeDownloadFile(HttpListenerRequest req, HttpListenerResponse res, string rel)
        {
            string decoded = Uri.UnescapeDataString(rel).Replace('/', Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(OutputDir, decoded));
            string rootFull = Path.GetFullPath(OutputDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                WriteJsonError(res, 404, "File not found");
                return;
            }
            byte[] bytes = File.ReadAllBytes(full);
            res.StatusCode = 200;
            res.ContentType = "application/octet-stream";
            res.Headers["Content-Disposition"] = "attachment; filename=\"" + Path.GetFileName(full) + "\"";
            res.ContentLength64 = bytes.Length;
            res.OutputStream.Write(bytes, 0, bytes.Length);
            res.OutputStream.Close();
        }

        private static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                string raw = sr.ReadToEnd();
                if (string.IsNullOrWhiteSpace(raw))
                    return new Dictionary<string, object>();
                var ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 10 * 1024 * 1024;
                var obj = ser.Deserialize<Dictionary<string, object>>(raw);
                return obj ?? new Dictionary<string, object>();
            }
        }

        private static void WriteJson(HttpListenerResponse res, int code, object payload)
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 20 * 1024 * 1024;
            string json = ser.Serialize(payload);
            byte[] data = Encoding.UTF8.GetBytes(json);
            res.StatusCode = code;
            res.ContentType = "application/json; charset=utf-8";
            res.Headers["Cache-Control"] = "no-store";
            res.ContentLength64 = data.Length;
            res.OutputStream.Write(data, 0, data.Length);
            res.OutputStream.Close();
        }

        private static void WriteJsonError(HttpListenerResponse res, int code, string msg)
        {
            try
            {
                WriteJson(res, code, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", msg }
                });
            }
            catch { }
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static string BytesToHex(byte[] data)
        {
            if (data == null) return "";
            var sb = new StringBuilder(data.Length * 2);
            for (int i = 0; i < data.Length; i++) sb.AppendFormat("{0:x2}", data[i]);
            return sb.ToString();
        }

        public static byte[] HexToBytes(string hex)
        {
            string s = (hex ?? "").Replace(" ", "").Replace("-", "").Replace(":", "").Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            if (s.Length % 2 != 0) throw new UserErrorException(400, "Hex string length must be even");
            byte[] res = new byte[s.Length / 2];
            for (int i = 0; i < res.Length; i++)
                res[i] = byte.Parse(s.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return res;
        }
    }

    internal class UserErrorException : Exception
    {
        public int StatusCode;
        public UserErrorException(int code, string msg) : base(msg) { StatusCode = code; }
    }

    internal static class JsonHelp
    {
        public static string Str(Dictionary<string, object> d, string k, string defVal)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v, CultureInfo.InvariantCulture);
            return defVal;
        }
        public static bool Bool(Dictionary<string, object> d, string k, bool defVal)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                if (v is bool) return (bool)v;
                bool b;
                if (bool.TryParse(Convert.ToString(v), out b)) return b;
            }
            return defVal;
        }
        public static int Int(Dictionary<string, object> d, string k, int defVal)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int n;
                if (int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out n)) return n;
            }
            return defVal;
        }
    }

    internal static class ToolLocator
    {
        public static string FindPicotool()
        {
            string local = Path.Combine(Program.BinDir, "picotool.exe");
            if (File.Exists(local)) return local;
            return FindOnPath("picotool.exe");
        }

        public static string FindOpenSsl()
        {
            string[] candidates = new string[]
            {
                Path.Combine(Program.BinDir, "openssl.exe"),
                @"C:\Program Files\Git\usr\bin\openssl.exe",
                @"C:\Program Files\Git\mingw64\bin\openssl.exe",
                @"C:\Program Files (x86)\Git\usr\bin\openssl.exe",
                @"C:\Program Files\OpenSSL-Win64\bin\openssl.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
                if (File.Exists(candidates[i])) return candidates[i];
            return FindOnPath("openssl.exe");
        }

        public static string FindNode()
        {
            string p = FindOnPath("node.exe");
            if (!string.IsNullOrEmpty(p)) return p;
            string prog = @"C:\Program Files\nodejs\node.exe";
            return File.Exists(prog) ? prog : null;
        }

        public static string FindGh()
        {
            string p = FindOnPath("gh.exe");
            if (!string.IsNullOrEmpty(p)) return p;
            string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\gh\bin\gh.exe");
            if (File.Exists(local)) return local;
            string prog = @"C:\Program Files\GitHub CLI\gh.exe";
            return File.Exists(prog) ? prog : null;
        }

        private static string FindOnPath(string exe)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] parts = pathEnv.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string dir = parts[i].Trim();
                if (dir.Length == 0) continue;
                try
                {
                    string full = Path.Combine(dir, exe);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        public static string RunProcess(string exe, string args, string workDir, Dictionary<string, string> extraEnv, string stdinText, out int exitCode)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = args;
            psi.WorkingDirectory = string.IsNullOrEmpty(workDir) ? Program.HostRoot : workDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = (stdinText != null);
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            if (extraEnv != null)
            {
                foreach (var kv in extraEnv) psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
            using (var proc = Process.Start(psi))
            {
                if (stdinText != null)
                {
                    proc.StandardInput.Write(stdinText);
                    proc.StandardInput.Close();
                }
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                exitCode = proc.ExitCode;
                if (!string.IsNullOrEmpty(stderr))
                    return (stdout + "\n" + stderr).Trim();
                return (stdout ?? "").Trim();
            }
        }

        public static string QuoteArg(string a)
        {
            if (a == null) return "\"\"";
            if (a.Length > 0 && a.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return a;
            return "\"" + a.Replace("\"", "\\\"") + "\"";
        }
    }

    internal static class PcScClient
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SCARD_IO_REQUEST
        {
            public uint dwProtocol;
            public uint cbPciLength;
        }

        [DllImport("winscard.dll")]
        private static extern int SCardEstablishContext(uint dwScope, IntPtr pvReserved1, IntPtr pvReserved2, out IntPtr phContext);

        [DllImport("winscard.dll")]
        private static extern int SCardReleaseContext(IntPtr hContext);

        [DllImport("winscard.dll", CharSet = CharSet.Unicode)]
        private static extern int SCardListReaders(IntPtr hContext, string mszGroups, char[] mszReaders, ref uint pcchReaders);

        [DllImport("winscard.dll", CharSet = CharSet.Unicode)]
        private static extern int SCardConnect(IntPtr hContext, string szReader, uint dwShareMode, uint dwPreferredProtocols, out IntPtr phCard, out uint pdwActiveProtocol);

        [DllImport("winscard.dll")]
        private static extern int SCardDisconnect(IntPtr hCard, uint dwDisposition);

        [DllImport("winscard.dll", CharSet = CharSet.Unicode)]
        private static extern int SCardStatus(IntPtr hCard, char[] szReaderName, ref uint pcchReaderLen, out uint pdwState, out uint pdwProtocol, byte[] pbAtr, ref uint pcbAtrLen);

        [DllImport("winscard.dll")]
        private static extern int SCardTransmit(IntPtr hCard, ref SCARD_IO_REQUEST pioSendPci, byte[] pbSendBuffer, int cbSendLength, ref SCARD_IO_REQUEST pioRecvPci, byte[] pbRecvBuffer, ref int pcbRecvLength);

        private static readonly byte[] MGMT_AID = new byte[] { 0xA0, 0x00, 0x00, 0x05, 0x27, 0x47, 0x11, 0x17 };
        private static readonly byte[] RESCUE_AID = new byte[] { 0xA0, 0x58, 0x3F, 0xC1, 0x9B, 0x7E, 0x4F, 0x21 };
        private static readonly byte[] PIV_AID = new byte[] { 0xA0, 0x00, 0x00, 0x03, 0x08, 0x00, 0x00, 0x10, 0x00, 0x01, 0x00 };
        private static readonly byte[] OPENPGP_AID = new byte[] { 0xD2, 0x76, 0x00, 0x01, 0x24, 0x01 };
        private static readonly byte[] OATH_AID = new byte[] { 0xA0, 0x00, 0x00, 0x05, 0x27, 0x21, 0x01 };

        private static readonly string[] SealLabels = new string[]
        {
            "UNCHECKED（此固件未执行自动封闭检查）",
            "UNPROVISIONED（尚未烧录 OTP Page 58 主密钥）",
            "SEALED（已封闭锁定：BOOTSEL/非安全读取已关闭，迁移锁存已写入）",
            "MIGRATION_PENDING（存在待迁移凭证，请按提示完成验证/插拔）",
            "SCRUB_PENDING（闪存擦洗未完成，请重启设备完成擦洗）",
            "INCOMPLETE（OTP 烧录不完整或校验失败，已拒绝自动封闭，切勿重复烧录）",
            "READ_FAILED（OTP 读取失败，无法验证自动封闭）",
            "FOREIGN_LOCK（检测到意外的 OTP 锁位，已拒绝自动封闭）",
            "WRITE_FAILED（OTP 封闭写入/回读失败，请重启重试）",
            "TEST_KEYS（当前为测试密钥固件，真实 OTP 封闭已禁用）",
            "PARTIAL_LATCH（访问已封闭但锁存冗余未写全，请勿重复烧录）",
            "INCOMPLETE_LOCK（安全访问锁状态异常，请勿重复烧录）"
        };

        private sealed class CardSession : IDisposable
        {
            public IntPtr Ctx;
            public IntPtr Card;
            public uint Proto;
            public string Reader;
            public byte[] Atr;

            public void Dispose()
            {
                if (Card != IntPtr.Zero) { try { SCardDisconnect(Card, 0); } catch { } Card = IntPtr.Zero; }
                if (Ctx != IntPtr.Zero) { try { SCardReleaseContext(Ctx); } catch { } Ctx = IntPtr.Zero; }
            }
        }

        private static string[] ListReaders(IntPtr ctx)
        {
            uint len = 0;
            int rc = SCardListReaders(ctx, null, null, ref len);
            if (rc != 0 || len <= 1) return new string[0];
            char[] buf = new char[len];
            rc = SCardListReaders(ctx, null, buf, ref len);
            if (rc != 0) return new string[0];
            return new string(buf).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static CardSession ConnectTarget(bool exclusive)
        {
            IntPtr ctx;
            int rc = SCardEstablishContext(0, IntPtr.Zero, IntPtr.Zero, out ctx);
            if (rc != 0) throw new UserErrorException(500, string.Format("SCardEstablishContext failed: 0x{0:X8}", rc));

            try
            {
                string[] all = ListReaders(ctx);
                if (all.Length == 0)
                    throw new UserErrorException(404, "未检测到 PC/SC 智能卡读卡器，请确认 RS-Key 已插入且 CCID 接口已启用。");

                var hits = new List<string>();
                for (int i = 0; i < all.Length; i++)
                {
                    string r = all[i];
                    if (r.IndexOf("RS-Key", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        r.IndexOf("RSK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        r.IndexOf("rs-key-0001", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hits.Add(r);
                    }
                }

                // Fallback: probe Rescue AID (01 02 08 06 header) in case product string was customized
                if (hits.Count == 0)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        IntPtr c;
                        uint p;
                        if (SCardConnect(ctx, all[i], 2, 3, out c, out p) == 0)
                        {
                            try
                            {
                                byte[] d; int sw;
                                if (Select(c, p, RESCUE_AID, out d, out sw) && sw == 0x9000 && d.Length == 12 &&
                                    d[0] == 0x01 && d[1] == 0x02 && d[2] == 0x08 && d[3] == 0x06)
                                {
                                    hits.Add(all[i]);
                                }
                            }
                            finally
                            {
                                SCardDisconnect(c, 0);
                            }
                        }
                    }
                }

                if (hits.Count == 0)
                    throw new UserErrorException(404, "未找到 RS-Key 智能卡读卡器。当前读卡器: " + string.Join(", ", all));
                if (exclusive && hits.Count > 1)
                    throw new UserErrorException(409, "检测到多个 RS-Key 读卡器，为防止误写请只保留一个设备: " + string.Join(", ", hits.ToArray()));

                IntPtr card;
                uint proto;
                uint shareMode = 2; // SCARD_SHARE_SHARED (works cleanly alongside Windows services)
                rc = SCardConnect(ctx, hits[0], shareMode, 3, out card, out proto);
                if (rc != 0)
                    throw new UserErrorException(500, string.Format("连接智能卡失败: 0x{0:X8}", rc));

                char[] rname = new char[256];
                uint rlen = 256, state = 0, atrLen = 64;
                byte[] atr = new byte[64];
                SCardStatus(card, rname, ref rlen, out state, out proto, atr, ref atrLen);
                byte[] atrTrim = new byte[atrLen];
                Array.Copy(atr, atrTrim, (int)atrLen);

                return new CardSession { Ctx = ctx, Card = card, Proto = proto, Reader = hits[0], Atr = atrTrim };
            }
            catch
            {
                SCardReleaseContext(ctx);
                throw;
            }
        }

        private static bool TransmitRaw(IntPtr card, uint proto, byte[] apdu, out byte[] data, out int sw)
        {
            data = new byte[0];
            sw = 0;
            var pci = new SCARD_IO_REQUEST { dwProtocol = proto, cbPciLength = (uint)Marshal.SizeOf(typeof(SCARD_IO_REQUEST)) };
            var rpci = pci;
            byte[] buf = new byte[514];
            int recvLen = buf.Length;
            int rc = SCardTransmit(card, ref pci, apdu, apdu.Length, ref rpci, buf, ref recvLen);
            if (rc != 0 || recvLen < 2) return false;
            sw = (buf[recvLen - 2] << 8) | buf[recvLen - 1];
            data = new byte[recvLen - 2];
            Array.Copy(buf, data, data.Length);
            return true;
        }

        private static bool Select(IntPtr card, uint proto, byte[] aid, out byte[] data, out int sw)
        {
            byte[] apdu = new byte[6 + aid.Length];
            apdu[0] = 0x00; apdu[1] = 0xA4; apdu[2] = 0x04; apdu[3] = 0x00; apdu[4] = (byte)aid.Length;
            Array.Copy(aid, 0, apdu, 5, aid.Length);
            apdu[5 + aid.Length] = 0x00;
            return TransmitRaw(card, proto, apdu, out data, out sw);
        }

        private static Dictionary<int, byte[]> ParseLenPrefixedTlv(byte[] payload)
        {
            var map = new Dictionary<int, byte[]>();
            if (payload == null || payload.Length < 1) return map;
            int total = payload[0];
            int end = Math.Min(payload.Length, 1 + total);
            int i = 1;
            while (i + 2 <= end)
            {
                int tag = payload[i];
                int len = payload[i + 1];
                i += 2;
                if (i + len > end) break;
                byte[] val = new byte[len];
                Array.Copy(payload, i, val, 0, len);
                map[tag] = val;
                i += len;
            }
            return map;
        }

        private static List<KeyValuePair<int, byte[]>> ParsePlainTlv(byte[] data)
        {
            var list = new List<KeyValuePair<int, byte[]>>();
            if (data == null) return list;
            int i = 0;
            while (i + 2 <= data.Length)
            {
                int tag = data[i];
                int len = data[i + 1];
                i += 2;
                if (i + len > data.Length) break;
                byte[] val = new byte[len];
                Array.Copy(data, i, val, 0, len);
                list.Add(new KeyValuePair<int, byte[]>(tag, val));
                i += len;
            }
            return list;
        }

        public static Dictionary<string, object> GetDeviceStatus()
        {
            try
            {
                using (var s = ConnectTarget(false))
                {
                    var res = new Dictionary<string, object>();
                    res["ok"] = true;
                    res["connected"] = true;
                    res["reader"] = s.Reader;
                    res["atr"] = Program.BytesToHex(s.Atr).ToUpperInvariant();

                    byte[] d; int sw;

                    // 1. Management READ_CONFIG
                    var mgmt = new Dictionary<string, object>();
                    if (Select(s.Card, s.Proto, MGMT_AID, out d, out sw) && sw == 0x9000)
                    {
                        mgmt["available"] = true;
                        mgmt["selectBanner"] = Encoding.ASCII.GetString(d);
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x00, 0x1D, 0x00, 0x00, 0x00 }, out d, out sw) && sw == 0x9000)
                        {
                            var tlv = ParseLenPrefixedTlv(d);
                            byte[] v;
                            if (tlv.TryGetValue(0x01, out v) && v.Length >= 2) mgmt["usbSupported"] = (v[0] << 8) | v[1];
                            if (tlv.TryGetValue(0x03, out v) && v.Length >= 2) mgmt["usbEnabled"] = (v[0] << 8) | v[1];
                            if (tlv.TryGetValue(0x02, out v) && v.Length == 4) mgmt["serial"] = ((uint)v[0] << 24) | ((uint)v[1] << 16) | ((uint)v[2] << 8) | v[3];
                            if (tlv.TryGetValue(0x05, out v) && v.Length == 3) mgmt["fwVersion"] = string.Format("{0}.{1}.{2}", v[0], v[1], v[2]);
                            if (tlv.TryGetValue(0x08, out v) && v.Length >= 1) mgmt["deviceFlags"] = v[0];
                            if (tlv.TryGetValue(0x0A, out v) && v.Length >= 1) mgmt["configLocked"] = (v[0] != 0);
                        }
                    }
                    else
                    {
                        mgmt["available"] = false;
                    }
                    res["management"] = mgmt;

                    // 2. Rescue Applet
                    var rescue = new Dictionary<string, object>();
                    if (Select(s.Card, s.Proto, RESCUE_AID, out d, out sw) && sw == 0x9000)
                    {
                        rescue["available"] = true;
                        if (d.Length >= 12) rescue["chipSerial"] = Program.BytesToHex(SubBytes(d, 4, 8));

                        // P1=0x01 PHY
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x01, 0x00, 0x00 }, out d, out sw) && sw == 0x9000)
                        {
                            var phy = new Dictionary<string, object>();
                            var tlvs = ParsePlainTlv(d);
                            for (int i = 0; i < tlvs.Count; i++)
                            {
                                int tag = tlvs[i].Key; byte[] val = tlvs[i].Value;
                                if (tag == 0x04 && val.Length >= 1) phy["ledPin"] = val[0];
                                else if (tag == 0x0C && val.Length >= 1) phy["ledDriver"] = val[0];
                                else if (tag == 0x0D && val.Length >= 1) phy["ledOrder"] = val[0];
                                else if (tag == 0x0E && val.Length >= 1) phy["ledNum"] = val[0];
                                else if (tag == 0x08 && val.Length >= 1) phy["touchTimeout"] = val[0];
                                else if (tag == 0x0F) phy["manufacturer"] = Encoding.UTF8.GetString(val).TrimEnd('\0');
                                else if (tag == 0x09) phy["product"] = Encoding.UTF8.GetString(val).TrimEnd('\0');
                            }
                            rescue["phy"] = phy;
                        }

                        // P1=0x02 Flash KV info
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x02, 0x00, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 20)
                        {
                            rescue["flash"] = new Dictionary<string, object>
                            {
                                { "free", ReadU32BE(d, 0) },
                                { "used", ReadU32BE(d, 4) },
                                { "kvTotal", ReadU32BE(d, 8) },
                                { "nfiles", ReadU32BE(d, 12) },
                                { "flashSize", ReadU32BE(d, 16) }
                            };
                        }

                        // P1=0x03 Secure Boot hardware status
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x03, 0x00, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 3)
                        {
                            rescue["secureBoot"] = new Dictionary<string, object>
                            {
                                { "enabled", d[0] != 0 },
                                { "locked", d[1] != 0 },
                                { "bootkey", d[2] }
                            };
                        }

                        // P1=0x06 Rollback
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x06, 0x00, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 3)
                        {
                            rescue["rollback"] = new Dictionary<string, object>
                            {
                                { "required", d[0] != 0 },
                                { "version", d[1] },
                                { "capacity", d[2] }
                            };
                        }

                        // P1=0x09 Page 58 seal status (fallback to P1=0x07 / legacy v0.4.11)
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x09, 0x00, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 4)
                        {
                            int stCode = d[1];
                            int left = (d[2] << 8) | d[3];
                            string lbl = (stCode >= 0 && stCode < SealLabels.Length) ? SealLabels[stCode] : ("UNKNOWN(" + stCode + ")");
                            rescue["otpSeal"] = new Dictionary<string, object>
                            {
                                { "state", stCode },
                                { "label", lbl },
                                { "preOtpLeft", left },
                                { "pendingActions", DescribePreOtpLeft(left) }
                            };
                        }
                        else if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x07, 0x00, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 2)
                        {
                            int left = (d[0] << 8) | d[1];
                            rescue["otpSeal"] = new Dictionary<string, object>
                            {
                                { "state", 0 },
                                { "label", left == 0 ? "PRE_OTP_OK（1E/07 迁移已完成，可执行封闭 Page 58）" : "MIGRATION_PENDING（存在待迁移凭证，请按提示完成后再封闭）" },
                                { "preOtpLeft", left },
                                { "pendingActions", DescribePreOtpLeft(left) }
                            };
                        }
                        else if (sw == 0x6A86)
                        {
                            rescue["otpSeal"] = new Dictionary<string, object>
                            {
                                { "state", 0 },
                                { "label", "LEGACY_FIRMWARE（v0.4.x 固件无自动封闭状态上报；烧录 Page 58 重启迁移后请手动执行“封闭 Page 58”）" },
                                { "preOtpLeft", 0 },
                                { "pendingActions", new List<string>() }
                            };
                        }
                    }
                    else
                    {
                        rescue["available"] = false;
                    }
                    res["rescue"] = rescue;

                    // 3. OpenPGP / PIV / OATH quick health
                    var applets = new Dictionary<string, object>();
                    if (Select(s.Card, s.Proto, PIV_AID, out d, out sw) && sw == 0x9000)
                    {
                        string pivVer = "";
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x00, 0xFD, 0x00, 0x00, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 3)
                            pivVer = string.Format("{0}.{1}.{2}", d[0], d[1], d[2]);
                        applets["piv"] = new Dictionary<string, object> { { "ok", true }, { "version", pivVer } };
                    }
                    else applets["piv"] = new Dictionary<string, object> { { "ok", false } };

                    if (Select(s.Card, s.Proto, OPENPGP_AID, out d, out sw) && sw == 0x9000)
                    {
                        var pgp = new Dictionary<string, object> { { "ok", true } };
                        if (TransmitRaw(s.Card, s.Proto, new byte[] { 0x00, 0xCA, 0x00, 0xC4, 0x00 }, out d, out sw) && sw == 0x9000 && d.Length >= 7)
                            pgp["pinRetries"] = string.Format("{0}/{1}/{2}", d[4], d[5], d[6]);
                        applets["openpgp"] = pgp;
                    }
                    else applets["openpgp"] = new Dictionary<string, object> { { "ok", false } };

                    if (Select(s.Card, s.Proto, OATH_AID, out d, out sw) && sw == 0x9000)
                    {
                        var names = new List<string>();
                        var oathBuf = new MemoryStream();
                        bool listOk = TransmitRaw(s.Card, s.Proto, new byte[] { 0x00, 0xA1, 0x00, 0x00, 0x00 }, out d, out sw);
                        while (listOk)
                        {
                            oathBuf.Write(d, 0, d.Length);
                            if ((sw >> 8) == 0x61)
                                listOk = TransmitRaw(s.Card, s.Proto, new byte[] { 0x00, 0xA5, 0x00, 0x00, 0x00 }, out d, out sw);
                            else
                                break;
                        }
                        if (listOk && sw == 0x9000)
                        {
                            var tlvs = ParsePlainTlv(oathBuf.ToArray());
                            for (int i = 0; i < tlvs.Count; i++)
                                if (tlvs[i].Key == 0x72 && tlvs[i].Value.Length > 1)
                                    names.Add(Encoding.UTF8.GetString(tlvs[i].Value, 1, tlvs[i].Value.Length - 1));
                        }
                        applets["oath"] = new Dictionary<string, object> { { "ok", true }, { "credentials", names } };
                    }
                    else applets["oath"] = new Dictionary<string, object> { { "ok", false } };

                    res["applets"] = applets;
                    return res;
                }
            }
            catch (UserErrorException uex)
            {
                if (uex.StatusCode == 404)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "connected", false },
                        { "message", uex.Message }
                    };
                }
                throw;
            }
        }

        public static Dictionary<string, object> SetUsbCapabilities(int mask, string unlockHex)
        {
            using (var s = ConnectTarget(true))
            {
                byte[] d; int sw;
                if (!Select(s.Card, s.Proto, MGMT_AID, out d, out sw) || sw != 0x9000)
                    throw new UserErrorException(500, "无法选择 Management Applet");

                var inner = new MemoryStream();
                inner.WriteByte(0x03);
                inner.WriteByte(0x02);
                inner.WriteByte((byte)((mask >> 8) & 0xFF));
                inner.WriteByte((byte)(mask & 0xFF));

                if (!string.IsNullOrWhiteSpace(unlockHex))
                {
                    byte[] code = Program.HexToBytes(unlockHex);
                    if (code.Length != 16) throw new UserErrorException(400, "配置解锁码必须为 16 字节（32 个十六进制字符）");
                    inner.WriteByte(0x0B);
                    inner.WriteByte(16);
                    inner.Write(code, 0, 16);
                }

                byte[] innerArr = inner.ToArray();
                byte[] apdu = new byte[6 + innerArr.Length];
                apdu[0] = 0x00; apdu[1] = 0x1C; apdu[2] = 0x00; apdu[3] = 0x00;
                apdu[4] = (byte)(innerArr.Length + 1);
                apdu[5] = (byte)innerArr.Length;
                Array.Copy(innerArr, 0, apdu, 6, innerArr.Length);

                if (!TransmitRaw(s.Card, s.Proto, apdu, out d, out sw))
                    throw new UserErrorException(500, "WRITE_CONFIG 通信失败");
                if (sw == 0x6985)
                    throw new UserErrorException(409, "设备拒绝写入 (SW=6985)：strict-config 固件需要按一下板载 SW1 确认");
                if (sw == 0x6986)
                    throw new UserErrorException(409, "设备配置已锁定 (SW=6986)，请提供配置解锁码");
                if (sw == 0x63C0)
                    throw new UserErrorException(403, "配置解锁码错误 (SW=63C0)");
                if (sw != 0x9000)
                    throw new UserErrorException(500, string.Format("WRITE_CONFIG 失败: SW={0:X4}", sw));

                return new Dictionary<string, object> { { "ok", true }, { "usbEnabled", mask } };
            }
        }

        public static Dictionary<string, object> UpdatePhy(Dictionary<string, object> body)
        {
            using (var s = ConnectTarget(true))
            {
                byte[] d; int sw;
                if (!Select(s.Card, s.Proto, RESCUE_AID, out d, out sw) || sw != 0x9000)
                    throw new UserErrorException(500, "无法选择 Rescue Applet");

                if (!TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x01, 0x00, 0x00 }, out d, out sw) || sw != 0x9000)
                    throw new UserErrorException(500, string.Format("读取当前 PHY 配置失败: SW={0:X4}", sw));

                var tlvs = ParsePlainTlv(d);
                if (body.ContainsKey("ledPin") && body["ledPin"] != null)
                {
                    int v = JsonHelp.Int(body, "ledPin", -1);
                    if (v < 0 || v > 29) throw new UserErrorException(400, "ledPin 必须在 0..29");
                    UpsertByte(tlvs, 0x04, (byte)v);
                }
                if (body.ContainsKey("ledDriver") && body["ledDriver"] != null)
                {
                    int v = JsonHelp.Int(body, "ledDriver", -1);
                    if (v < 1 || v > 4) throw new UserErrorException(400, "ledDriver 必须为 1(gpio), 2(pimoroni), 3(ws2812), 4(rgb_gpio)");
                    UpsertByte(tlvs, 0x0C, (byte)v);
                }
                if (body.ContainsKey("ledOrder") && body["ledOrder"] != null)
                {
                    int v = JsonHelp.Int(body, "ledOrder", -1);
                    if (v != 0 && v != 1) throw new UserErrorException(400, "ledOrder 必须为 0(rgb) 或 1(grb)");
                    UpsertByte(tlvs, 0x0D, (byte)v);
                }
                if (body.ContainsKey("ledNum") && body["ledNum"] != null)
                {
                    int v = JsonHelp.Int(body, "ledNum", -1);
                    if (v < 1 || v > 255) throw new UserErrorException(400, "ledNum 必须在 1..255");
                    UpsertByte(tlvs, 0x0E, (byte)v);
                }
                if (body.ContainsKey("touchTimeout") && body["touchTimeout"] != null)
                {
                    int v = JsonHelp.Int(body, "touchTimeout", -1);
                    if (v < 10 || v > 255) throw new UserErrorException(400, "touchTimeout 必须在 10..255 秒");
                    UpsertByte(tlvs, 0x08, (byte)v);
                }
                if (body.ContainsKey("manufacturer"))
                {
                    string mfr = JsonHelp.Str(body, "manufacturer", "").Trim();
                    if (mfr.Length > 0) UpsertStr(tlvs, 0x0F, mfr);
                }
                if (body.ContainsKey("product"))
                {
                    string prod = JsonHelp.Str(body, "product", "").Trim();
                    if (prod.Length > 0) UpsertStr(tlvs, 0x09, prod);
                }

                var ms = new MemoryStream();
                for (int i = 0; i < tlvs.Count; i++)
                {
                    ms.WriteByte((byte)tlvs[i].Key);
                    ms.WriteByte((byte)tlvs[i].Value.Length);
                    ms.Write(tlvs[i].Value, 0, tlvs[i].Value.Length);
                }
                byte[] blob = ms.ToArray();
                if (blob.Length > 250) throw new UserErrorException(400, "PHY 记录超出长度限制");

                byte[] apdu = new byte[5 + blob.Length];
                apdu[0] = 0x80; apdu[1] = 0x1C; apdu[2] = 0x01; apdu[3] = 0x00; apdu[4] = (byte)blob.Length;
                Array.Copy(blob, 0, apdu, 5, blob.Length);

                if (!TransmitRaw(s.Card, s.Proto, apdu, out d, out sw))
                    throw new UserErrorException(500, "写入 PHY 通信中断");
                if (sw == 0x6985)
                    throw new UserErrorException(409, "写入 PHY 被拒绝 (SW=6985)：超时或未按板载 SW1 确认");
                if (sw == 0x6986)
                    throw new UserErrorException(409, "设备配置锁已开启 (SW=6986)，无法写入 PHY");
                if (sw != 0x9000)
                    throw new UserErrorException(500, string.Format("写入 PHY 失败: SW={0:X4}", sw));

                return new Dictionary<string, object> { { "ok", true }, { "message", "PHY 已写入（将在下次重启后生效）" } };
            }
        }

        public static Dictionary<string, object> Reboot(bool bootsel)
        {
            using (var s = ConnectTarget(true))
            {
                byte[] d; int sw;
                if (!Select(s.Card, s.Proto, RESCUE_AID, out d, out sw) || sw != 0x9000)
                    throw new UserErrorException(500, "无法选择 Rescue Applet");

                byte[] apdu = new byte[] { 0x80, 0x1F, (byte)(bootsel ? 0x01 : 0x00), 0x00, 0x00 };
                bool txOk = TransmitRaw(s.Card, s.Proto, apdu, out d, out sw);
                if (txOk && sw == 0x6985)
                    throw new UserErrorException(409, "重启到 BOOTSEL 需要按一下板载 SW1 确认 (SW=6985)");
                if (txOk && sw != 0x9000)
                    throw new UserErrorException(500, string.Format("重启指令失败: SW={0:X4}", sw));

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "bootsel", bootsel },
                    { "message", bootsel ? "已请求重启进入 BOOTSEL（RP2350）" : "已请求热重启" }
                };
            }
        }

        public static Dictionary<string, object> LockPage58(bool dryRun, string confirmText)
        {
            using (var s = ConnectTarget(true))
            {
                byte[] d; int sw;
                if (!Select(s.Card, s.Proto, RESCUE_AID, out d, out sw) || sw != 0x9000)
                    throw new UserErrorException(500, "无法选择 Rescue Applet");
                string serial = d.Length >= 12 ? Program.BytesToHex(SubBytes(d, 4, 8)) : "";

                bool hasPreCheck = TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x07, 0x00, 0x00 }, out d, out sw);
                bool legacyNoPreCheck = false;
                if (hasPreCheck && sw == 0x9000 && d.Length >= 2)
                {
                    int left = (d[0] << 8) | d[1];
                    if (left != 0)
                    {
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "serial", serial },
                            { "preOtpLeft", left },
                            { "pendingActions", DescribePreOtpLeft(left) },
                            { "error", "尚有未迁移的记录，固件不允许封闭 Page 58" }
                        };
                    }
                }
                else if (sw == 0x6A86)
                {
                    legacyNoPreCheck = true;
                }
                else
                {
                    throw new UserErrorException(500, string.Format("读取 pre-burn 迁移状态失败: SW={0:X4}", sw));
                }

                if (dryRun)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "dryRun", true },
                        { "serial", serial },
                        { "legacyFirmware", legacyNoPreCheck },
                        { "message", legacyNoPreCheck
                            ? "预检通过（v0.4.x 固件无 1E/07 查询）：确认已烧录 Page 58 并重启完成迁移后可执行 LOCK58（执行时需按一次 SW1 确认；之后 BOOTSEL 将无法再读取 Page 58）"
                            : "预检通过：所有设备绑定记录已完成迁移，可执行 LOCK58" }
                    };
                }
                if (!string.Equals((confirmText ?? "").Trim(), "LOCK-PAGE58", StringComparison.Ordinal))
                    throw new UserErrorException(400, "请输入精确确认词 LOCK-PAGE58");

                byte[] lockApdu = new byte[] { 0x80, 0x1B, 0x58, 0x00, 0x06, (byte)'L', (byte)'O', (byte)'C', (byte)'K', (byte)'5', (byte)'8', 0x00 };
                if (!TransmitRaw(s.Card, s.Proto, lockApdu, out d, out sw) || sw != 0x9000)
                {
                    if (sw == 0x6985)
                        throw new UserErrorException(409, "OTP_LOCK(58) 拒绝 (SW=6985)：未烧录 MKEK、未按 SW1 触摸确认，或锁位状态异常");
                    throw new UserErrorException(500, string.Format("OTP_LOCK(58) 失败: SW={0:X4}", sw));
                }

                return new Dictionary<string, object> { { "ok", true }, { "serial", serial }, { "message", "Page 58 已永久锁定（以后在 BOOTSEL 下无法再读取 Page 58，仅安全固件内部可用）" } };
            }
        }

        public static Dictionary<string, object> RollbackRequire(bool dryRun, string confirmText)
        {
            using (var s = ConnectTarget(true))
            {
                byte[] d; int sw;
                if (!Select(s.Card, s.Proto, RESCUE_AID, out d, out sw) || sw != 0x9000)
                    throw new UserErrorException(500, "无法选择 Rescue Applet");
                string serial = d.Length >= 12 ? Program.BytesToHex(SubBytes(d, 4, 8)) : "";

                if (!TransmitRaw(s.Card, s.Proto, new byte[] { 0x80, 0x1E, 0x06, 0x00, 0x00 }, out d, out sw) || sw != 0x9000 || d.Length < 3)
                    throw new UserErrorException(500, string.Format("读取防回滚状态失败: SW={0:X4}", sw));

                bool required = d[0] != 0;
                int ver = d[1];
                int cap = d[2];
                if (required)
                    return new Dictionary<string, object> { { "ok", true }, { "alreadyFused", true }, { "serial", serial }, { "version", ver }, { "capacity", cap }, { "message", "ROLLBACK_REQUIRED 已熔断生效，无需重复操作" } };
                if (dryRun)
                    return new Dictionary<string, object> { { "ok", true }, { "dryRun", true }, { "serial", serial }, { "version", ver }, { "capacity", cap }, { "message", "预检通过：可写入 ROLLBACK_REQUIRED" } };
                if (!string.Equals((confirmText ?? "").Trim(), "ROLLBACK-REQUIRED", StringComparison.Ordinal))
                    throw new UserErrorException(400, "请输入精确确认词 ROLLBACK-REQUIRED");

                byte[] rbApdu = new byte[] { 0x80, 0x1B, 0x48, 0x00, 0x06, (byte)'R', (byte)'O', (byte)'L', (byte)'L', (byte)'B', (byte)'K', 0x00 };
                if (!TransmitRaw(s.Card, s.Proto, rbApdu, out d, out sw))
                    throw new UserErrorException(500, "OTP_LOCK(48) 通信失败");
                if (sw == 0x6985)
                    throw new UserErrorException(409, "设备拒绝 (SW=6985)：尚未开启 Secure Boot，无法熔断防回滚位");
                if (sw != 0x9000)
                    throw new UserErrorException(500, string.Format("OTP_LOCK(48) 失败: SW={0:X4}", sw));

                return new Dictionary<string, object> { { "ok", true }, { "serial", serial }, { "message", "ROLLBACK_REQUIRED 已永久启用" } };
            }
        }

        private static List<string> DescribePreOtpLeft(int left)
        {
            var list = new List<string>();
            if (left == 0xFFFF) { list.Add("尚未检测到已烧录的 Page 58 主密钥；若已烧录请重新插拔一次"); return list; }
            if (left == 0xFFFE) { list.Add("本次启动未能读取主密钥，请物理拔插一次设备（不要仅热重启）"); return list; }
            if ((left & 0x0001) != 0) list.Add("FIDO 种子/凭证待迁移：验证一次 FIDO PIN 后重插");
            if ((left & 0x0002) != 0) list.Add("设备密钥待迁移：重新插拔一次");
            if ((left & 0x0004) != 0) list.Add("PIV 密钥待迁移：重新插拔一次");
            if ((left & 0x0008) != 0) list.Add("OATH 数据待迁移：验证一次 OATH 访问口令后重插");
            if ((left & 0x0010) != 0) list.Add("OTP 槽位待迁移：重新插拔一次");
            if ((left & 0x0020) != 0) list.Add("存储权限待迁移：重新插拔一次完成根迁移");
            return list;
        }

        private static void UpsertByte(List<KeyValuePair<int, byte[]>> tlvs, int tag, byte value)
        {
            for (int i = 0; i < tlvs.Count; i++)
            {
                if (tlvs[i].Key == tag) { tlvs[i] = new KeyValuePair<int, byte[]>(tag, new byte[] { value }); return; }
            }
            tlvs.Add(new KeyValuePair<int, byte[]>(tag, new byte[] { value }));
        }

        private static void UpsertStr(List<KeyValuePair<int, byte[]>> tlvs, int tag, string s)
        {
            byte[] raw = Encoding.UTF8.GetBytes(s);
            if (raw.Length < 1 || raw.Length > 30) throw new UserErrorException(400, "USB 字符串 UTF-8 长度必须在 1..30 字节");
            byte[] val = new byte[raw.Length + 1];
            Array.Copy(raw, val, raw.Length);
            val[raw.Length] = 0x00;
            for (int i = 0; i < tlvs.Count; i++)
            {
                if (tlvs[i].Key == tag) { tlvs[i] = new KeyValuePair<int, byte[]>(tag, val); return; }
            }
            tlvs.Add(new KeyValuePair<int, byte[]>(tag, val));
        }

        private static byte[] SubBytes(byte[] src, int offset, int len)
        {
            byte[] dst = new byte[len];
            Array.Copy(src, offset, dst, 0, len);
            return dst;
        }

        private static uint ReadU32BE(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }
    }

    internal static class KeyManager
    {
        private static readonly Regex SafeName = new Regex(@"^[a-zA-Z0-9_-]{1,48}$");

        public static string KeyDir(string name)
        {
            if (string.IsNullOrEmpty(name) || !SafeName.IsMatch(name))
                throw new UserErrorException(400, "密钥名称仅允许 1-48 位字母、数字、下划线或短横线");
            return Path.Combine(Program.KeysDir, name);
        }

        private static bool IsEncryptedPem(string pem)
        {
            return pem.IndexOf("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal) >= 0 ||
                   pem.IndexOf("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal) >= 0;
        }

        public static List<Dictionary<string, object>> ListKeys()
        {
            var result = new List<Dictionary<string, object>>();
            if (!Directory.Exists(Program.KeysDir)) return result;
            string[] dirs = Directory.GetDirectories(Program.KeysDir);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            var ser = new JavaScriptSerializer();
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                string priv = Path.Combine(dir, "secure_boot_key.pem");
                string pub = Path.Combine(dir, "secure_boot_pub.pem");
                string otpJson = Path.Combine(dir, "otp_secureboot.json");
                string metaFile = Path.Combine(dir, "meta.json");
                if (!File.Exists(priv)) continue;

                string pemText = File.ReadAllText(priv, Encoding.UTF8);
                var meta = new Dictionary<string, object>();
                if (File.Exists(metaFile))
                {
                    try { meta = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(metaFile, Encoding.UTF8)) ?? meta; }
                    catch { }
                }
                string bootkey0 = "";
                if (File.Exists(otpJson))
                {
                    try
                    {
                        var od = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(otpJson, Encoding.UTF8));
                        object fpObj;
                        if (od != null && od.TryGetValue("bootkey0", out fpObj) && fpObj is ArrayList)
                        {
                            var arr = (ArrayList)fpObj;
                            byte[] fp = new byte[arr.Count];
                            for (int j = 0; j < arr.Count; j++) fp[j] = Convert.ToByte(arr[j]);
                            bootkey0 = Program.BytesToHex(fp);
                        }
                    }
                    catch { }
                }

                result.Add(new Dictionary<string, object>
                {
                    { "name", Path.GetFileName(dir) },
                    { "encrypted", IsEncryptedPem(pemText) },
                    { "hasPublic", File.Exists(pub) },
                    { "hasOtpJson", File.Exists(otpJson) },
                    { "bootkey0Hex", bootkey0 },
                    { "pubDerSha256", JsonHelp.Str(meta, "pub_der_sha256", "") },
                    { "createdAt", JsonHelp.Str(meta, "created_at", "") }
                });
            }
            return result;
        }

        public static Dictionary<string, object> GenerateKey(string name, string passphrase, bool overwrite)
        {
            string kdir = KeyDir(name);
            string priv = Path.Combine(kdir, "secure_boot_key.pem");
            string pub = Path.Combine(kdir, "secure_boot_pub.pem");
            string metaFile = Path.Combine(kdir, "meta.json");
            if (File.Exists(priv) && !overwrite)
                throw new UserErrorException(409, "密钥 '" + name + "' 已存在，请更换名称或勾选覆盖");

            Directory.CreateDirectory(kdir);
            string openssl = ToolLocator.FindOpenSsl();
            string node = ToolLocator.FindNode();
            string pubDerSha256;

            if (!string.IsNullOrEmpty(openssl))
            {
                pubDerSha256 = GenerateWithOpenSsl(openssl, priv, pub, passphrase);
            }
            else if (!string.IsNullOrEmpty(node))
            {
                pubDerSha256 = GenerateWithNode(node, priv, pub, passphrase);
            }
            else
            {
                throw new UserErrorException(500, "未找到 openssl.exe 或 node.exe，请安装 Git for Windows 或 Node.js，或直接导入已有 secp256k1 PEM 私钥");
            }

            var meta = new Dictionary<string, object>
            {
                { "name", name },
                { "curve", "secp256k1" },
                { "encrypted", !string.IsNullOrEmpty(passphrase) },
                { "pub_der_sha256", pubDerSha256 },
                { "created_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) }
            };
            File.WriteAllText(metaFile, new JavaScriptSerializer().Serialize(meta), new UTF8Encoding(false));
            return new Dictionary<string, object> { { "ok", true }, { "key", meta } };
        }

        public static Dictionary<string, object> ImportKey(string name, string pemContent, string passphrase, bool overwrite)
        {
            string kdir = KeyDir(name);
            string priv = Path.Combine(kdir, "secure_boot_key.pem");
            string pub = Path.Combine(kdir, "secure_boot_pub.pem");
            string metaFile = Path.Combine(kdir, "meta.json");
            if (string.IsNullOrWhiteSpace(pemContent) || pemContent.IndexOf("PRIVATE KEY", StringComparison.Ordinal) < 0)
                throw new UserErrorException(400, "无效 PEM 内容：未找到 PRIVATE KEY 头");
            if (File.Exists(priv) && !overwrite)
                throw new UserErrorException(409, "密钥 '" + name + "' 已存在");

            bool enc = IsEncryptedPem(pemContent);
            if (enc && string.IsNullOrEmpty(passphrase))
                throw new UserErrorException(400, "导入的为加密私钥，请输入解密口令");

            Directory.CreateDirectory(kdir);
            string tmpPriv = Path.Combine(kdir, ".import_tmp.pem");
            File.WriteAllText(tmpPriv, pemContent.Trim() + "\n", new UTF8Encoding(false));
            try
            {
                string pubDerSha256;
                string openssl = ToolLocator.FindOpenSsl();
                string node = ToolLocator.FindNode();
                if (!string.IsNullOrEmpty(openssl))
                    pubDerSha256 = VerifyAndExtractPubOpenSsl(openssl, tmpPriv, pub, passphrase, enc);
                else if (!string.IsNullOrEmpty(node))
                    pubDerSha256 = VerifyAndExtractPubNode(node, tmpPriv, pub, passphrase, enc);
                else
                    throw new UserErrorException(500, "未找到 openssl.exe 或 node.exe，无法校验导入的 PEM 曲线类型");

                File.WriteAllText(priv, pemContent.Trim() + "\n", new UTF8Encoding(false));
                var meta = new Dictionary<string, object>
                {
                    { "name", name },
                    { "curve", "secp256k1" },
                    { "encrypted", enc },
                    { "pub_der_sha256", pubDerSha256 },
                    { "created_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) }
                };
                File.WriteAllText(metaFile, new JavaScriptSerializer().Serialize(meta), new UTF8Encoding(false));
                return new Dictionary<string, object> { { "ok", true }, { "key", meta } };
            }
            finally
            {
                ShredFile(tmpPriv);
            }
        }

        public static void PrepareUnencryptedForPicotool(string keyName, string passphrase, string outTempPem)
        {
            string priv = Path.Combine(KeyDir(keyName), "secure_boot_key.pem");
            if (!File.Exists(priv)) throw new UserErrorException(404, "签名私钥 '" + keyName + "' 不存在");
            string pemText = File.ReadAllText(priv, Encoding.UTF8);
            if (!IsEncryptedPem(pemText))
            {
                File.Copy(priv, outTempPem, true);
                return;
            }
            if (string.IsNullOrEmpty(passphrase))
                throw new UserErrorException(400, "私钥 '" + keyName + "' 已加密，请输入私钥口令");

            string openssl = ToolLocator.FindOpenSsl();
            string node = ToolLocator.FindNode();
            if (!string.IsNullOrEmpty(openssl))
            {
                var env = new Dictionary<string, string> { { "RSK_KEY_PASS", passphrase } };
                int ec;
                string res = ToolLocator.RunProcess(openssl,
                    "ec -in " + ToolLocator.QuoteArg(priv) + " -passin env:RSK_KEY_PASS -out " + ToolLocator.QuoteArg(outTempPem),
                    Program.HostRoot, env, null, out ec);
                if (ec != 0 || !File.Exists(outTempPem))
                    throw new UserErrorException(400, "私钥口令不正确，无法解密: " + res);
            }
            else if (!string.IsNullOrEmpty(node))
            {
                var env = new Dictionary<string, string>
                {
                    { "RSK_KEY_PASS", passphrase },
                    { "RSK_PRIV_IN", priv },
                    { "RSK_PRIV_OUT", outTempPem }
                };
                string js = "const fs=require('fs'),c=require('crypto');" +
                    "const k=c.createPrivateKey({key:fs.readFileSync(process.env.RSK_PRIV_IN),passphrase:process.env.RSK_KEY_PASS});" +
                    "fs.writeFileSync(process.env.RSK_PRIV_OUT,k.export({type:'pkcs8',format:'pem'}));";
                int ec;
                string res = ToolLocator.RunProcess(node, "-e " + ToolLocator.QuoteArg(js), Program.HostRoot, env, null, out ec);
                if (ec != 0 || !File.Exists(outTempPem))
                    throw new UserErrorException(400, "私钥口令不正确，无法解密: " + res);
            }
            else
            {
                throw new UserErrorException(500, "未找到 openssl.exe 或 node.exe，无法解密口令保护的私钥");
            }
        }

        public static void ShredFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                long len = new FileInfo(path).Length;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    byte[] zeros = new byte[4096];
                    long rem = len;
                    while (rem > 0)
                    {
                        int chunk = (int)Math.Min(rem, zeros.Length);
                        fs.Write(zeros, 0, chunk);
                        rem -= chunk;
                    }
                    fs.Flush(true);
                }
            }
            catch { }
            try { File.Delete(path); } catch { }
        }

        private static string GenerateWithOpenSsl(string openssl, string priv, string pub, string passphrase)
        {
            int ec;
            string rawKey = ToolLocator.RunProcess(openssl, "ecparam -genkey -name secp256k1 -noout", Program.HostRoot, null, null, out ec);
            if (ec != 0 || rawKey.IndexOf("PRIVATE KEY", StringComparison.Ordinal) < 0)
                throw new UserErrorException(500, "OpenSSL 生成 secp256k1 私钥失败: " + rawKey);

            if (!string.IsNullOrEmpty(passphrase))
            {
                var env = new Dictionary<string, string> { { "RSK_KEY_PASS", passphrase } };
                string encOut = ToolLocator.RunProcess(openssl,
                    "pkcs8 -topk8 -v2 aes-256-cbc -iter 600000 -passout env:RSK_KEY_PASS -out " + ToolLocator.QuoteArg(priv),
                    Program.HostRoot, env, rawKey + "\n", out ec);
                if (ec != 0) throw new UserErrorException(500, "PKCS#8 加密私钥失败: " + encOut);
            }
            else
            {
                File.WriteAllText(priv, rawKey.Trim() + "\n", new UTF8Encoding(false));
            }

            var pEnv = string.IsNullOrEmpty(passphrase) ? null : new Dictionary<string, string> { { "RSK_KEY_PASS", passphrase } };
            string pubArgs = "ec -in " + ToolLocator.QuoteArg(priv) + " -pubout -out " + ToolLocator.QuoteArg(pub);
            if (pEnv != null) pubArgs += " -passin env:RSK_KEY_PASS";
            string pubOut = ToolLocator.RunProcess(openssl, pubArgs, Program.HostRoot, pEnv, null, out ec);
            if (ec != 0) throw new UserErrorException(500, "导出公钥失败: " + pubOut);

            return ComputePubDerSha256OpenSsl(openssl, pub);
        }

        private static string VerifyAndExtractPubOpenSsl(string openssl, string privIn, string pubOut, string passphrase, bool enc)
        {
            var env = enc ? new Dictionary<string, string> { { "RSK_KEY_PASS", passphrase } } : null;
            string chkArgs = "ec -in " + ToolLocator.QuoteArg(privIn) + " -noout -text";
            if (enc) chkArgs += " -passin env:RSK_KEY_PASS";
            int ec;
            string txt = ToolLocator.RunProcess(openssl, chkArgs, Program.HostRoot, env, null, out ec);
            if (ec != 0) throw new UserErrorException(400, "无法解析私钥或口令错误");
            if (txt.IndexOf("secp256k1", StringComparison.OrdinalIgnoreCase) < 0)
                throw new UserErrorException(400, "私钥曲线不是 secp256k1");

            string pubArgs = "ec -in " + ToolLocator.QuoteArg(privIn) + " -pubout -out " + ToolLocator.QuoteArg(pubOut);
            if (enc) pubArgs += " -passin env:RSK_KEY_PASS";
            string res = ToolLocator.RunProcess(openssl, pubArgs, Program.HostRoot, env, null, out ec);
            if (ec != 0) throw new UserErrorException(500, "提取公钥失败: " + res);
            return ComputePubDerSha256OpenSsl(openssl, pubOut);
        }

        private static string ComputePubDerSha256OpenSsl(string openssl, string pubPem)
        {
            string tmpDer = pubPem + ".der.tmp";
            try
            {
                int ec;
                ToolLocator.RunProcess(openssl, "ec -pubin -in " + ToolLocator.QuoteArg(pubPem) + " -outform DER -out " + ToolLocator.QuoteArg(tmpDer), Program.HostRoot, null, null, out ec);
                if (ec != 0 || !File.Exists(tmpDer)) return "";
                using (var sha = SHA256.Create())
                    return Program.BytesToHex(sha.ComputeHash(File.ReadAllBytes(tmpDer)));
            }
            finally
            {
                try { File.Delete(tmpDer); } catch { }
            }
        }

        private static string GenerateWithNode(string node, string priv, string pub, string passphrase)
        {
            var env = new Dictionary<string, string>
            {
                { "RSK_PRIV_OUT", priv },
                { "RSK_PUB_OUT", pub },
                { "RSK_KEY_PASS", passphrase ?? "" }
            };
            string js = "const fs=require('fs'),c=require('crypto');" +
                "const p=c.generateKeyPairSync('ec',{namedCurve:'secp256k1'});" +
                "const pass=process.env.RSK_KEY_PASS;" +
                "const opt=pass?{type:'pkcs8',format:'pem',cipher:'aes-256-cbc',passphrase:pass}:{type:'pkcs8',format:'pem'};" +
                "fs.writeFileSync(process.env.RSK_PRIV_OUT,p.privateKey.export(opt));" +
                "fs.writeFileSync(process.env.RSK_PUB_OUT,p.publicKey.export({type:'spki',format:'pem'}));" +
                "const der=p.publicKey.export({type:'spki',format:'der'});" +
                "process.stdout.write(c.createHash('sha256').update(der).digest('hex'));";
            int ec;
            string outStr = ToolLocator.RunProcess(node, "-e " + ToolLocator.QuoteArg(js), Program.HostRoot, env, null, out ec);
            if (ec != 0) throw new UserErrorException(500, "Node 生成 secp256k1 密钥失败: " + outStr);
            return outStr.Trim();
        }

        private static string VerifyAndExtractPubNode(string node, string privIn, string pubOut, string passphrase, bool enc)
        {
            var env = new Dictionary<string, string>
            {
                { "RSK_PRIV_IN", privIn },
                { "RSK_PUB_OUT", pubOut },
                { "RSK_KEY_PASS", passphrase ?? "" }
            };
            string js = "const fs=require('fs'),c=require('crypto');" +
                "const opt={key:fs.readFileSync(process.env.RSK_PRIV_IN)};" +
                "if(process.env.RSK_KEY_PASS) opt.passphrase=process.env.RSK_KEY_PASS;" +
                "const k=c.createPrivateKey(opt);" +
                "if(k.asymmetricKeyType!=='ec'||k.asymmetricKeyDetails.namedCurve!=='secp256k1'){process.exit(2);}" +
                "const pub=c.createPublicKey(k);" +
                "fs.writeFileSync(process.env.RSK_PUB_OUT,pub.export({type:'spki',format:'pem'}));" +
                "process.stdout.write(c.createHash('sha256').update(pub.export({type:'spki',format:'der'})).digest('hex'));";
            int ec;
            string outStr = ToolLocator.RunProcess(node, "-e " + ToolLocator.QuoteArg(js), Program.HostRoot, env, null, out ec);
            if (ec != 0) throw new UserErrorException(400, "无法解析私钥（口令错误或非 secp256k1 曲线）");
            return outStr.Trim();
        }
    }

    internal static class PicotoolSvc
    {
        private const int Crit1Row = 0x40;
        private const int Crit1Copies = 8;
        private const int Crit1Threshold = 3;
        private const int BootFlags0Row = 0x48;
        private const int BootFlags1Row = 0x4B;
        private const int BootVersion0Row = 0x4E;
        private const int BootVersion1Row = 0x51;
        private const int BootKey0Row = 0x80;
        private const int BootKeyStride = 0x10;
        private const int NKeySlots = 4;
        private const int BootKeyFpLen = 32;
        private const int Page1Lock1Row = 0xF83;
        private const int Page2Lock1Row = 0xF85;
        private const int PageLockBlRo = 0x141414;
        private const int RollbackReqBit = 1 << 11;
        private const int HardenMask = (1 << 1) | (1 << 2) | (1 << 4) | (3 << 5); // 0x76

        private const int DevkRow = 0xE80;
        private const int MkekRow = 0xE90;
        private const int KeyRows = 16;
        private const int ChaffOffset = 0x20;
        private const int Lock1Row = 0xFF5;

        // secp256k1 curve order N (big-endian)
        private static readonly byte[] K256N = new byte[]
        {
            0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0xFE,
            0xBA,0xAE,0xDC,0xE6,0xAF,0x48,0xA0,0x3B,0xBF,0xD2,0x5E,0x8C,0xD0,0x36,0x41,0x41
        };

        private static string RequirePicotool()
        {
            string exe = ToolLocator.FindPicotool();
            if (string.IsNullOrEmpty(exe))
                throw new UserErrorException(404, "未找到 picotool.exe。请从 GitHub Release (win-tools-latest) 下载 picotool-ecdsa-win64.exe 并放入 web-host/bin/picotool.exe");
            return exe;
        }

        private static string RunPicotool(string args, out int ec)
        {
            string exe = RequirePicotool();
            string work = Path.GetDirectoryName(exe);
            return ToolLocator.RunProcess(exe, args, work, null, null, out ec);
        }

        public static Dictionary<string, object> GetBootselStatus()
        {
            var drives = new List<string>();
            try
            {
                DriveInfo[] all = DriveInfo.GetDrives();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].IsReady && all[i].DriveType == DriveType.Removable)
                    {
                        string lbl = (all[i].VolumeLabel ?? "").ToUpperInvariant();
                        if (lbl == "RP2350" || lbl == "RPI-RP2" || File.Exists(Path.Combine(all[i].RootDirectory.FullName, "INFO_UF2.TXT")))
                            drives.Add(all[i].RootDirectory.FullName + " (" + lbl + ")");
                    }
                }
            }
            catch { }

            string exe = ToolLocator.FindPicotool();
            if (string.IsNullOrEmpty(exe))
            {
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "hasPicotool", false },
                    { "detected", drives.Count > 0 },
                    { "multiple", false },
                    { "drives", drives },
                    { "rawInfo", "picotool.exe 未安装" }
                };
            }

            int ec;
            string info = RunPicotool("info", out ec);
            bool detected = (ec == 0 && info.IndexOf("RP2350", StringComparison.OrdinalIgnoreCase) >= 0);
            bool multiple = info.IndexOf("Multiple RP-series devices", StringComparison.OrdinalIgnoreCase) >= 0;
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "hasPicotool", true },
                { "detected", detected },
                { "multiple", multiple },
                { "drives", drives },
                { "rawInfo", info }
            };
        }

        public static Dictionary<string, object> SignArtifacts(Dictionary<string, object> body)
        {
            string fwElf = ResolveAllowedInputFile(JsonHelp.Str(body, "firmwareElf", ""));
            string wipeElf = JsonHelp.Str(body, "wipeElf", "");
            if (!string.IsNullOrWhiteSpace(wipeElf)) wipeElf = ResolveAllowedInputFile(wipeElf);

            string keyName = JsonHelp.Str(body, "keyName", "");
            string passphrase = JsonHelp.Str(body, "passphrase", "");
            int major = JsonHelp.Int(body, "major", 1);
            int minor = JsonHelp.Int(body, "minor", 0);
            int rollback = JsonHelp.Int(body, "rollback", 1);

            if (!fwElf.EndsWith(".elf", StringComparison.OrdinalIgnoreCase))
                throw new UserErrorException(400, "固件输入必须为 .elf 文件（切勿对 .uf2 直接签名）");
            if (major < 0 || major > 65535 || minor < 0 || minor > 65535)
                throw new UserErrorException(400, "major/minor 必须在 0..65535");
            if (rollback < 0 || rollback > 47)
                throw new UserErrorException(400, "rollback 必须在 0..47（0 表示暂不写防回滚版本）");

            string jobId = "signed-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string jobDir = Path.Combine(Program.OutputDir, jobId);
            Directory.CreateDirectory(jobDir);

            string tempKey = Path.Combine(jobDir, ".tmp_unenc_key.pem");
            var logLines = new List<string>();
            try
            {
                KeyManager.PrepareUnencryptedForPicotool(keyName, passphrase, tempKey);

                int ec;
                string fwInfoBefore = RunPicotool("info -a " + ToolLocator.QuoteArg(fwElf), out ec);
                if (ec != 0) throw new UserErrorException(400, "picotool info 检查输入 ELF 失败: " + fwInfoBefore);
                if (fwInfoBefore.IndexOf("NSBOOT(-)", StringComparison.Ordinal) < 0)
                    logLines.Add("提示：未在输入 ELF 检测到 NSBOOT(-) 隔离分区，请确认其为 SoftX-FIDO TrustZone 产物");
                else
                    logLines.Add("输入 ELF 分区隔离检查通过：NSBOOT(-)");

                string fwSignedElf = Path.Combine(jobDir, "firmware-signed.elf");
                string fwSignedUf2 = Path.Combine(jobDir, "firmware-signed.uf2");
                string otpJson = Path.Combine(jobDir, "otp_secureboot.json");

                string sealArgs = "seal --sign --hash " + ToolLocator.QuoteArg(fwElf) + " -t elf " +
                    ToolLocator.QuoteArg(fwSignedElf) + " -t elf " + ToolLocator.QuoteArg(tempKey) + " " +
                    ToolLocator.QuoteArg(otpJson) + " --major " + major + " --minor " + minor;
                if (rollback > 0) sealArgs += " --rollback " + rollback;

                string sealOut = RunPicotool(sealArgs, out ec);
                if (ec != 0) throw new UserErrorException(500, "固件签名失败: " + sealOut);

                string convOut = RunPicotool("uf2 convert " + ToolLocator.QuoteArg(fwSignedElf) + " -t elf " + ToolLocator.QuoteArg(fwSignedUf2), out ec);
                if (ec != 0) throw new UserErrorException(500, "UF2 转换失败: " + convOut);

                string verifyFw = VerifySignedUf2(fwSignedUf2);
                logLines.Add("firmware-signed.uf2 验签通过 (hash: verified, signature: verified)");

                // Copy otp_secureboot.json to key directory as well so Stage A can pick it easily
                File.Copy(otpJson, Path.Combine(KeyManager.KeyDir(keyName), "otp_secureboot.json"), true);

                string wipeSignedUf2 = "";
                string verifyWipe = "";
                if (!string.IsNullOrEmpty(wipeElf))
                {
                    if (!wipeElf.EndsWith(".elf", StringComparison.OrdinalIgnoreCase))
                        throw new UserErrorException(400, "rsk-wipe 输入必须为 .elf 文件");
                    string wElf = Path.Combine(jobDir, "rsk-wipe-signed.elf");
                    wipeSignedUf2 = Path.Combine(jobDir, "rsk-wipe-signed.uf2");
                    string wSeal = "seal --sign --hash " + ToolLocator.QuoteArg(wipeElf) + " -t elf " +
                        ToolLocator.QuoteArg(wElf) + " -t elf " + ToolLocator.QuoteArg(tempKey) +
                        " --major " + major + " --minor " + minor + (rollback > 0 ? (" --rollback " + rollback) : "");
                    string wOut = RunPicotool(wSeal, out ec);
                    if (ec != 0) throw new UserErrorException(500, "rsk-wipe 签名失败: " + wOut);
                    string wcOut = RunPicotool("uf2 convert " + ToolLocator.QuoteArg(wElf) + " -t elf " + ToolLocator.QuoteArg(wipeSignedUf2), out ec);
                    if (ec != 0) throw new UserErrorException(500, "rsk-wipe UF2 转换失败: " + wcOut);
                    verifyWipe = VerifySignedUf2(wipeSignedUf2);
                    logLines.Add("rsk-wipe-signed.uf2 验签通过 (hash: verified, signature: verified)");
                }

                // SHA256SUMS.txt
                var sums = new List<string>();
                string[] outFiles = Directory.GetFiles(jobDir);
                Array.Sort(outFiles, StringComparer.OrdinalIgnoreCase);
                using (var sha = SHA256.Create())
                {
                    for (int i = 0; i < outFiles.Length; i++)
                    {
                        string fn = Path.GetFileName(outFiles[i]);
                        if (fn.StartsWith(".", StringComparison.Ordinal) || fn == "SHA256SUMS.txt") continue;
                        string h = Program.BytesToHex(sha.ComputeHash(File.ReadAllBytes(outFiles[i])));
                        sums.Add(h + "  " + fn);
                    }
                }
                File.WriteAllLines(Path.Combine(jobDir, "SHA256SUMS.txt"), sums.ToArray(), new UTF8Encoding(false));

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "jobId", jobId },
                    { "outputDir", jobDir },
                    { "firmwareUf2", fwSignedUf2 },
                    { "wipeUf2", wipeSignedUf2 },
                    { "otpJson", otpJson },
                    { "logs", logLines },
                    { "verifyReport", verifyFw + (string.IsNullOrEmpty(verifyWipe) ? "" : ("\n\n--- rsk-wipe ---\n" + verifyWipe)) }
                };
            }
            finally
            {
                KeyManager.ShredFile(tempKey);
            }
        }

        private static string VerifySignedUf2(string uf2Path)
        {
            int ec;
            string info = RunPicotool("info -a " + ToolLocator.QuoteArg(uf2Path), out ec);
            if (ec != 0) throw new UserErrorException(500, "picotool info 校验失败: " + info);
            if (!Regex.IsMatch(info, @"hash:\s+verified") || !Regex.IsMatch(info, @"signature:\s+verified"))
                throw new UserErrorException(500, Path.GetFileName(uf2Path) + " 未通过签名门禁（hash/signature 非 verified）:\n" + info);
            return info;
        }

        private static bool IsRamUf2(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                {
                    if (fs.Length < 32) return false;
                    byte[] hdr = new byte[32];
                    if (fs.Read(hdr, 0, 32) != 32) return false;
                    uint magic0 = BitConverter.ToUInt32(hdr, 0);
                    uint addr = BitConverter.ToUInt32(hdr, 12);
                    return magic0 == 0x0A324655u && addr >= 0x20000000u && addr < 0x30000000u;
                }
            }
            catch
            {
                return false;
            }
        }

        public static Dictionary<string, object> FlashUf2(string uf2Path, bool rebootAfter)
        {
            string full = ResolveAllowedInputFile(uf2Path);
            if (!full.EndsWith(".uf2", StringComparison.OrdinalIgnoreCase))
                throw new UserErrorException(400, "只能刷入 .uf2 文件");
            RequireSingleBootsel();

            bool ramExec = IsRamUf2(full) && rebootAfter;
            int ec;
            string loadCmd = (ramExec ? "load -v -x " : "load -v ") + ToolLocator.QuoteArg(full);
            string loadOut = RunPicotool(loadCmd, out ec);
            if (ec != 0) throw new UserErrorException(500, "picotool load 刷写失败: " + loadOut);

            string rebootOut = "";
            if (rebootAfter && !ramExec)
            {
                int rc2;
                rebootOut = RunPicotool("reboot", out rc2);
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "output", (loadOut + "\n" + rebootOut).Trim() }
            };
        }

        private static void RequireSingleBootsel()
        {
            int ec;
            string info = RunPicotool("info", out ec);
            if (ec != 0 || info.IndexOf("RP2350", StringComparison.OrdinalIgnoreCase) < 0)
                throw new UserErrorException(404, "未检测到处于 BOOTSEL 模式的 RP2350 设备（请按住 SW1 插入或先执行 BOOTSEL 重启）");
            if (info.IndexOf("Multiple RP-series devices", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new UserErrorException(409, "检测到多台 RP2350 处于 BOOTSEL 模式！为防止烧错设备，请仅连接目标主板");
        }

        private static uint ReadOtpRow(int row, bool ecc)
        {
            int ec;
            string flag = ecc ? "-e" : "-r";
            string outStr = RunPicotool("otp get " + flag + " -n 0x" + row.ToString("x"), out ec);
            if (ec != 0)
                throw new UserErrorException(500, string.Format("读取 OTP 行 0x{0:X} 失败（请确认仅连接了一台处于 BOOTSEL 的 RP2350）: {1}", row, outStr));
            var m = Regex.Match(outStr, @"VALUE\s+(0x[0-9a-fA-F]+)");
            if (!m.Success)
                throw new UserErrorException(500, string.Format("无法解析 OTP 行 0x{0:X} 输出: {1}", row, outStr));
            uint val = Convert.ToUInt32(m.Groups[1].Value.Substring(2), 16);
            return ecc ? (val & 0xFFFFu) : (val & 0xFFFFFFu);
        }

        private static uint? TryReadOtpRow(int row, bool ecc)
        {
            int ec;
            string flag = ecc ? "-e" : "-r";
            string outStr = RunPicotool("otp get " + flag + " -n 0x" + row.ToString("x"), out ec);
            if (ec != 0) return null;
            var m = Regex.Match(outStr, @"VALUE\s+(0x[0-9a-fA-F]+)");
            if (!m.Success) return null;
            uint val = Convert.ToUInt32(m.Groups[1].Value.Substring(2), 16);
            return ecc ? (val & 0xFFFFu) : (val & 0xFFFFFFu);
        }

        private static uint Majority3(int baseRow)
        {
            uint a = ReadOtpRow(baseRow, false);
            uint b = ReadOtpRow(baseRow + 1, false);
            uint c = ReadOtpRow(baseRow + 2, false);
            return (a & b) | (a & c) | (b & c);
        }

        private static int PopCount(uint x)
        {
            int cnt = 0;
            while (x != 0) { cnt += (int)(x & 1u); x >>= 1; }
            return cnt;
        }

        private static bool PageWriteLocked(uint raw)
        {
            uint a = raw & 0xFFu, b = (raw >> 8) & 0xFFu, c = (raw >> 16) & 0xFFu;
            return (((a & b) | (a & c) | (b & c)) & 0x30u) != 0;
        }

        private static byte[] ReadBootKeySlot(int slot)
        {
            int baseRow = BootKey0Row + slot * BootKeyStride;
            byte[] fp = new byte[BootKeyFpLen];
            for (int i = 0; i < 16; i++)
            {
                uint v = ReadOtpRow(baseRow + i, false) & 0xFFFFu;
                fp[i * 2] = (byte)(v & 0xFFu);
                fp[i * 2 + 1] = (byte)((v >> 8) & 0xFFu);
            }
            return fp;
        }

        public static Dictionary<string, object> ReadSecureBootState()
        {
            RequireSingleBootsel();
            uint[] copies = new uint[Crit1Copies];
            for (int i = 0; i < Crit1Copies; i++) copies[i] = ReadOtpRow(Crit1Row + i, false);

            uint crit1 = 0;
            for (int bit = 0; bit < 24; bit++)
            {
                int setCount = 0;
                for (int i = 0; i < Crit1Copies; i++)
                    if ((copies[i] & (1u << bit)) != 0) setCount++;
                if (setCount >= Crit1Threshold) crit1 |= (1u << bit);
            }

            uint flags1 = Majority3(BootFlags1Row);
            uint flags0 = Majority3(BootFlags0Row);
            int bootVersion = PopCount(Majority3(BootVersion0Row)) + PopCount(Majority3(BootVersion1Row));

            var slots = new List<Dictionary<string, object>>();
            int keyValid = (int)(flags1 & 0xFu);
            int keyInvalid = (int)((flags1 >> 8) & 0xFu);
            for (int n = 0; n < NKeySlots; n++)
            {
                int baseRow = BootKey0Row + n * BootKeyStride;
                bool present = ReadOtpRow(baseRow, false) != 0 || ReadOtpRow(baseRow + 1, false) != 0;
                bool valid = (keyValid & (1 << n)) != 0;
                bool revoked = (keyInvalid & (1 << n)) != 0;
                slots.Add(new Dictionary<string, object>
                {
                    { "slot", n },
                    { "present", present },
                    { "valid", valid },
                    { "revoked", revoked },
                    { "fingerprintHex", present ? Program.BytesToHex(ReadBootKeySlot(n)) : "" }
                });
            }

            uint p1 = ReadOtpRow(Page1Lock1Row, false);
            uint p2 = ReadOtpRow(Page2Lock1Row, false);
            bool hardenComplete = true;
            for (int i = 0; i < Crit1Copies; i++)
                if ((copies[i] & HardenMask) != HardenMask) hardenComplete = false;

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "secureBootEnable", (crit1 & 1u) != 0 },
                { "secureDebugDisable", (crit1 & (1u << 1)) != 0 },
                { "debugDisable", (crit1 & (1u << 2)) != 0 },
                { "glitchEnable", (crit1 & (1u << 4)) != 0 },
                { "glitchSens", (int)((crit1 >> 5) & 3u) },
                { "hardenComplete", hardenComplete },
                { "keyValid", keyValid },
                { "keyInvalid", keyInvalid },
                { "slots", slots },
                { "page1Lock", p1 },
                { "page2Lock", p2 },
                { "pagesLocked", PageWriteLocked(p1) || PageWriteLocked(p2) },
                { "pagesSealed", ((p1 & PageLockBlRo) == PageLockBlRo) && ((p2 & PageLockBlRo) == PageLockBlRo) },
                { "rollbackRequired", (flags0 & RollbackReqBit) != 0 },
                { "bootVersion", bootVersion },
                { "crit1Copies", copies }
            };
        }

        public static Dictionary<string, object> StageALoadKey(Dictionary<string, object> body)
        {
            string otpJsonPath = ResolveAllowedInputFile(JsonHelp.Str(body, "otpJson", ""));
            int slot = JsonHelp.Int(body, "slot", 0);
            bool dryRun = JsonHelp.Bool(body, "dryRun", true);
            string confirm = JsonHelp.Str(body, "confirm", "");

            if (slot < 0 || slot >= NKeySlots) throw new UserErrorException(400, "slot 必须为 0..3");
            var st = ReadSecureBootState();
            if ((bool)st["pagesLocked"]) throw new UserErrorException(409, "Page 1/2 已被 BOOTSEL 写锁定，无法再写入启动密钥");

            int keyValid = (int)st["keyValid"];
            int keyInvalid = (int)st["keyInvalid"];
            var slots = (List<Dictionary<string, object>>)st["slots"];
            if ((bool)slots[slot]["present"] || ((keyValid & (1 << slot)) != 0) || ((keyInvalid & (1 << slot)) != 0))
                throw new UserErrorException(409, "Slot " + slot + " 已被占用或吊销，请选择其他空槽位");

            var ser = new JavaScriptSerializer();
            var otpData = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(otpJsonPath, Encoding.UTF8));
            object fpObj;
            if (otpData == null || !otpData.TryGetValue("bootkey0", out fpObj) || !(fpObj is ArrayList))
                throw new UserErrorException(400, "otp_secureboot.json 缺少有效的 bootkey0 字段");
            var arr = (ArrayList)fpObj;
            if (arr.Count != BootKeyFpLen)
                throw new UserErrorException(400, "bootkey0 长度必须为 32 字节");
            byte[] wantFp = new byte[BootKeyFpLen];
            for (int i = 0; i < BootKeyFpLen; i++) wantFp[i] = Convert.ToByte(arr[i]);

            int newValid = (keyValid | (1 << slot)) & 0xF;
            string cmdPreview = string.Format("picotool otp load bootkey_slot{0}.json  (bootkey{0}={1}, KEY_VALID=0x{2:X}->0x{3:X})",
                slot, Program.BytesToHex(wantFp), keyValid, newValid);

            if (dryRun)
                return new Dictionary<string, object> { { "ok", true }, { "dryRun", true }, { "command", cmdPreview }, { "state", st } };

            if (!string.Equals(confirm.Trim(), "LOAD-BOOTKEY", StringComparison.Ordinal))
                throw new UserErrorException(400, "请输入精确确认词 LOAD-BOOTKEY");

            string tmpJson = Path.Combine(Program.OutputDir, ".tmp_bootkey_slot_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var payload = new Dictionary<string, object>
                {
                    { "bootkey" + slot, arr },
                    { "boot_flags1", new Dictionary<string, object> { { "key_valid", newValid } } }
                };
                File.WriteAllText(tmpJson, ser.Serialize(payload), new UTF8Encoding(false));
                int ec;
                string loadOut = RunPicotool("otp load " + ToolLocator.QuoteArg(tmpJson), out ec);
                if (ec != 0) throw new UserErrorException(500, "Stage A 写入失败: " + loadOut);

                byte[] burned = ReadBootKeySlot(slot);
                if (Program.BytesToHex(burned) != Program.BytesToHex(wantFp))
                    throw new UserErrorException(500, "严重错误：Slot " + slot + " 回读指纹与期望不符，切勿继续启用 SECURE_BOOT_ENABLE！");
                var after = ReadSecureBootState();
                if (((int)after["keyValid"] & (1 << slot)) == 0)
                    throw new UserErrorException(500, "验证失败：KEY_VALID 未生效");

                return new Dictionary<string, object> { { "ok", true }, { "message", "Stage A 完成：公钥指纹已写入 Slot " + slot + " 并回读校验通过" }, { "state", after } };
            }
            finally
            {
                try { File.Delete(tmpJson); } catch { }
            }
        }

        public static Dictionary<string, object> StageBHarden(Dictionary<string, object> body)
        {
            bool dryRun = JsonHelp.Bool(body, "dryRun", true);
            string confirm = JsonHelp.Str(body, "confirm", "");

            var st = ReadSecureBootState();
            var slots = (List<Dictionary<string, object>>)st["slots"];
            bool anySlot = false;
            for (int i = 0; i < slots.Count; i++) if ((bool)slots[i]["present"]) anySlot = true;
            if (!anySlot) throw new UserErrorException(409, "尚未写入任何启动公钥指纹，请先执行 Stage A");
            if (!(bool)st["hardenComplete"] && PageWriteLocked((uint)st["page1Lock"]))
                throw new UserErrorException(409, "Page 1 已被写锁，无法完成硬件加固");

            uint[] copies = (uint[])st["crit1Copies"];
            var cmds = new List<string>();
            for (int i = 0; i < Crit1Copies; i++)
            {
                uint target = copies[i] | HardenMask;
                if (copies[i] != target)
                    cmds.Add(string.Format("picotool otp set -r 0x{0:x} 0x{1:x}", Crit1Row + i, target));
            }
            if (dryRun)
                return new Dictionary<string, object> { { "ok", true }, { "dryRun", true }, { "commands", cmds }, { "state", st } };
            if (!string.Equals(confirm.Trim(), "HARDEN-SECURE-BOOT", StringComparison.Ordinal))
                throw new UserErrorException(400, "请输入精确确认词 HARDEN-SECURE-BOOT");

            for (int i = 0; i < Crit1Copies; i++)
            {
                uint target = copies[i] | HardenMask;
                if (copies[i] != target)
                {
                    int row = Crit1Row + i;
                    int ec;
                    string res = RunPicotool(string.Format("otp set -r 0x{0:x} 0x{1:x}", row, target), out ec);
                    if (ec != 0) throw new UserErrorException(500, string.Format("写入 CRIT1 行 0x{0:X} 失败: {1}", row, res));
                    if (ReadOtpRow(row, false) != target)
                        throw new UserErrorException(500, string.Format("回读校验行 0x{0:X} 失败", row));
                }
            }
            var after = ReadSecureBootState();
            if (!(bool)after["hardenComplete"])
                throw new UserErrorException(500, "验证失败：CRIT1 加固位未能全部写入");
            return new Dictionary<string, object> { { "ok", true }, { "message", "Stage B 完成：已禁用 SWD 调试并启用 Glitch 防护" }, { "state", after } };
        }

        public static Dictionary<string, object> StageCEnable(Dictionary<string, object> body)
        {
            bool dryRun = JsonHelp.Bool(body, "dryRun", true);
            string confirm = JsonHelp.Str(body, "confirm", "");

            var st = ReadSecureBootState();
            var slots = (List<Dictionary<string, object>>)st["slots"];
            if (!(bool)slots[0]["present"] && ((int)st["keyValid"] & ~(int)st["keyInvalid"] & 0xF) == 0)
                throw new UserErrorException(409, "无有效且未吊销的启动公钥槽位，禁止启用强制签名");
            if ((bool)st["secureBootEnable"])
                return new Dictionary<string, object> { { "ok", true }, { "alreadyEnabled", true }, { "message", "SECURE_BOOT_ENABLE 已开启" }, { "state", st } };
            if (dryRun)
                return new Dictionary<string, object> { { "ok", true }, { "dryRun", true }, { "command", "picotool otp set OTP_DATA_CRIT1.SECURE_BOOT_ENABLE 1" }, { "state", st } };
            if (!string.Equals(confirm.Trim(), "ENABLE-SECURE-BOOT", StringComparison.Ordinal))
                throw new UserErrorException(400, "请输入精确确认词 ENABLE-SECURE-BOOT");

            int ec;
            string res = RunPicotool("otp set OTP_DATA_CRIT1.SECURE_BOOT_ENABLE 1", out ec);
            if (ec != 0) throw new UserErrorException(500, "Stage C 启用失败: " + res);
            var after = ReadSecureBootState();
            if (!(bool)after["secureBootEnable"])
                throw new UserErrorException(500, "回读校验失败：SECURE_BOOT_ENABLE 未置位");
            return new Dictionary<string, object> { { "ok", true }, { "message", "Stage C 完成：SECURE_BOOT_ENABLE 已永久开启！请立即重启并确认签名固件正常启动" }, { "state", after } };
        }

        public static Dictionary<string, object> StageDLock(Dictionary<string, object> body)
        {
            bool dryRun = JsonHelp.Bool(body, "dryRun", true);
            string confirm = JsonHelp.Str(body, "confirm", "");

            var st = ReadSecureBootState();
            if (!(bool)st["secureBootEnable"]) throw new UserErrorException(409, "必须先执行 Stage C 并验证签名启动后再锁死密钥槽");
            if (!(bool)st["hardenComplete"]) throw new UserErrorException(409, "必须先完成 Stage B 调试加固再锁定 Page 1");
            int trusted = (int)st["keyValid"] & ~(int)st["keyInvalid"] & 0xF;
            if (trusted == 0) throw new UserErrorException(409, "无有效可信槽位");
            if ((trusted & (trusted - 1)) != 0) throw new UserErrorException(409, "存在多个同时有效的槽位，请先吊销旧槽位再锁定");

            int invalidMask = (~trusted) & 0xF;
            var cmds = new string[]
            {
                string.Format("picotool otp set OTP_DATA_BOOT_FLAGS1.KEY_INVALID 0x{0:x}", invalidMask),
                string.Format("picotool otp set -r OTP_DATA_PAGE1_LOCK1 0x{0:x}", PageLockBlRo),
                string.Format("picotool otp set -r OTP_DATA_PAGE2_LOCK1 0x{0:x}", PageLockBlRo)
            };
            if (dryRun)
                return new Dictionary<string, object> { { "ok", true }, { "dryRun", true }, { "commands", cmds }, { "state", st } };
            if (!string.Equals(confirm.Trim(), "LOCK-SECURE-BOOT", StringComparison.Ordinal))
                throw new UserErrorException(400, "请输入精确确认词 LOCK-SECURE-BOOT");

            int ec;
            string r1 = RunPicotool(string.Format("otp set OTP_DATA_BOOT_FLAGS1.KEY_INVALID 0x{0:x}", invalidMask), out ec);
            if (ec != 0) throw new UserErrorException(500, "写入 KEY_INVALID 失败: " + r1);
            string r2 = RunPicotool(string.Format("otp set -r OTP_DATA_PAGE1_LOCK1 0x{0:x}", PageLockBlRo), out ec);
            if (ec != 0) throw new UserErrorException(500, "写入 PAGE1_LOCK1 失败: " + r2);
            string r3 = RunPicotool(string.Format("otp set -r OTP_DATA_PAGE2_LOCK1 0x{0:x}", PageLockBlRo), out ec);
            if (ec != 0) throw new UserErrorException(500, "写入 PAGE2_LOCK1 失败: " + r3);

            var after = ReadSecureBootState();
            if ((int)after["keyInvalid"] != invalidMask || !(bool)after["pagesSealed"])
                throw new UserErrorException(500, "回读校验未完全生效，请勿标记为已锁定");
            return new Dictionary<string, object> { { "ok", true }, { "message", "Stage D 完成：其余密钥槽位已吊销且 Page 1/2 已对 BOOTSEL 只读" }, { "state", after } };
        }

        public static Dictionary<string, object> Stage2BurnPage58(Dictionary<string, object> body)
        {
            bool dryRun = JsonHelp.Bool(body, "dryRun", true);
            string confirm = JsonHelp.Str(body, "confirm", "");
            RequireSingleBootsel();

            var rows = new List<int>();
            for (int i = 0; i < KeyRows; i++) rows.Add(DevkRow + i);
            for (int i = 0; i < KeyRows; i++) rows.Add(MkekRow + i);
            for (int i = 0; i < KeyRows; i++) rows.Add(DevkRow + ChaffOffset + i);
            for (int i = 0; i < KeyRows; i++) rows.Add(MkekRow + ChaffOffset + i);
            rows.Add(Lock1Row - 1);
            rows.Add(Lock1Row);

            for (int i = 0; i < rows.Count; i++)
            {
                uint? v = TryReadOtpRow(rows[i], false);
                if (!v.HasValue)
                    throw new UserErrorException(409, string.Format("预检中止：OTP 行 0x{0:X} 不可读（Page 58 可能已被封闭锁定）", rows[i]));
                if (v.Value != 0)
                    throw new UserErrorException(409, string.Format("预检中止：OTP 行 0x{0:X} 非空 (0x{1:X})，设备已烧录过主密钥，禁止重复烧写！", rows[i], v.Value));
            }

            if (dryRun)
            {
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "dryRun", true },
                    { "checkedRows", rows.Count },
                    { "message", string.Format("预检通过：Page 58 共 {0} 行全部为空白，可执行 MKEK + DEVK + Chaff 烧录", rows.Count) }
                };
            }

            if (!string.Equals(confirm.Trim(), "BURN-OTP-PAGE58", StringComparison.Ordinal))
                throw new UserErrorException(400, "请输入精确确认词 BURN-OTP-PAGE58");

            byte[] mkek = new byte[32];
            byte[] devk = new byte[32];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(mkek);
                while (true)
                {
                    rng.GetBytes(devk);
                    if (!IsAllZero(devk) && CompareBigEndian(devk, K256N) < 0) break;
                }
            }

            try
            {
                BurnEccKeyAndVerify(DevkRow, devk, "devk");
                BurnEccKeyAndVerify(MkekRow, mkek, "mkek");
                BurnChaffAndVerify(DevkRow, "devk_chaff");
                BurnChaffAndVerify(MkekRow, "mkek_chaff");

                int ec;
                string rbOut = RunPicotool("reboot -a", out ec);
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "message", "Page 58 (DEVK + MKEK + Chaff) 烧录与回读校验全部通过，设备正在重启并迁移擦洗闪存（期间切勿断电！等待 5-10 秒后查询 CCID 封闭状态）" },
                    { "rebootOutput", rbOut }
                };
            }
            finally
            {
                Array.Clear(mkek, 0, mkek.Length);
                Array.Clear(devk, 0, devk.Length);
            }
        }

        private static void BurnEccKeyAndVerify(int startRow, byte[] keyBytes, string label)
        {
            string tmp = Path.Combine(Program.OutputDir, ".tmp_" + label + "_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                File.WriteAllBytes(tmp, keyBytes);
                int ec;
                string outStr = RunPicotool(string.Format("otp load -e -s 0x{0:x} {1}", startRow, ToolLocator.QuoteArg(tmp)), out ec);
                if (ec != 0) throw new UserErrorException(500, "烧写 " + label + " 失败: " + outStr);
                for (int i = 0; i < KeyRows; i++)
                {
                    uint expected = (uint)(keyBytes[i * 2] | (keyBytes[i * 2 + 1] << 8));
                    uint actual = ReadOtpRow(startRow + i, true);
                    if (actual != expected)
                        throw new UserErrorException(500, string.Format("回读校验 {0} 行 0x{1:X} 失败（已中止且未重启）", label, startRow + i));
                }
            }
            finally
            {
                KeyManager.ShredFile(tmp);
            }
        }

        private static void BurnChaffAndVerify(int keyBaseRow, string label)
        {
            byte[] blob = new byte[KeyRows * 4];
            for (int i = 0; i < KeyRows; i++)
            {
                uint raw = ReadOtpRow(keyBaseRow + i, false);
                uint comp = raw ^ 0xFFFFFFu;
                blob[i * 4] = (byte)(comp & 0xFFu);
                blob[i * 4 + 1] = (byte)((comp >> 8) & 0xFFu);
                blob[i * 4 + 2] = (byte)((comp >> 16) & 0xFFu);
                blob[i * 4 + 3] = 0x00;
            }
            string tmp = Path.Combine(Program.OutputDir, ".tmp_" + label + "_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                File.WriteAllBytes(tmp, blob);
                int targetRow = keyBaseRow + ChaffOffset;
                int ec;
                string outStr = RunPicotool(string.Format("otp load -r -s 0x{0:x} {1}", targetRow, ToolLocator.QuoteArg(tmp)), out ec);
                if (ec != 0) throw new UserErrorException(500, "烧写 " + label + " 失败: " + outStr);
                for (int i = 0; i < KeyRows; i++)
                {
                    uint expected = (uint)(blob[i * 4] | (blob[i * 4 + 1] << 8) | (blob[i * 4 + 2] << 16));
                    uint actual = ReadOtpRow(targetRow + i, false);
                    if (actual != expected)
                        throw new UserErrorException(500, string.Format("回读校验 {0} 行 0x{1:X} 失败", label, targetRow + i));
                }
            }
            finally
            {
                Array.Clear(blob, 0, blob.Length);
                KeyManager.ShredFile(tmp);
            }
        }

        private static bool IsAllZero(byte[] b)
        {
            for (int i = 0; i < b.Length; i++) if (b[i] != 0) return false;
            return true;
        }

        private static int CompareBigEndian(byte[] a, byte[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
            }
            return 0;
        }

        private static string ResolveAllowedInputFile(string inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath)) throw new UserErrorException(400, "路径不能为空");
            string full = Path.GetFullPath(inputPath.Trim());
            if (!File.Exists(full)) throw new UserErrorException(404, "文件不存在: " + full);

            string userDl = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
            string[] allowedRoots = new string[]
            {
                Path.GetFullPath(Program.DownloadsDir),
                Path.GetFullPath(Program.OutputDir),
                Path.GetFullPath(Program.KeysDir),
                userDl
            };
            bool inside = false;
            for (int i = 0; i < allowedRoots.Length; i++)
            {
                string r = allowedRoots[i].TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(r, StringComparison.OrdinalIgnoreCase)) { inside = true; break; }
            }
            if (!inside)
                throw new UserErrorException(403, "为安全起见，仅允许选择 web-host/downloads、web-host/output、web-host/keys 或用户 Downloads 目录内的文件");
            if (full.StartsWith(Path.GetFullPath(Program.KeysDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !full.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                throw new UserErrorException(403, "web-host/keys 目录仅允许读取 otp_secureboot.json");
            }
            return full;
        }
    }

    internal static class ReleaseClient
    {
        private static readonly Regex SafeRepo = new Regex(@"^[a-zA-Z0-9._-]+/[a-zA-Z0-9._-]+$");
        private static readonly Regex SafeFile = new Regex(@"^[a-zA-Z0-9._-]+$");

        public static Dictionary<string, object> ListFiles()
        {
            var items = new List<Dictionary<string, object>>();
            if (Directory.Exists(Program.OutputDir))
            {
                string[] subDirs = Directory.GetDirectories(Program.OutputDir);
                Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
                Array.Reverse(subDirs);
                for (int i = 0; i < Math.Min(subDirs.Length, 10); i++)
                    AddFiles(items, subDirs[i], "output/" + Path.GetFileName(subDirs[i]));
            }
            if (Directory.Exists(Program.KeysDir))
            {
                string[] keyDirs = Directory.GetDirectories(Program.KeysDir);
                Array.Sort(keyDirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < keyDirs.Length; i++)
                    AddFiles(items, keyDirs[i], "keys/" + Path.GetFileName(keyDirs[i]), true);
            }
            AddFiles(items, Program.DownloadsDir, "downloads");
            string userDl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(userDl)) AddFiles(items, userDl, "user-downloads", true);
            return new Dictionary<string, object> { { "ok", true }, { "files", items } };
        }

        private static void AddFiles(List<Dictionary<string, object>> items, string dir, string source)
        {
            AddFiles(items, dir, source, false);
        }

        private static void AddFiles(List<Dictionary<string, object>> items, string dir, string source, bool otpJsonOnly)
        {
            if (!Directory.Exists(dir)) return;
            string[] files = Directory.GetFiles(dir);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                string fn = Path.GetFileName(files[i]);
                if (fn.StartsWith(".", StringComparison.Ordinal)) continue;
                bool isJson = fn.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                if (!fn.EndsWith(".elf", StringComparison.OrdinalIgnoreCase) &&
                    !fn.EndsWith(".uf2", StringComparison.OrdinalIgnoreCase) &&
                    !isJson) continue;
                if (otpJsonOnly && isJson && fn.IndexOf("otp", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (source.StartsWith("keys/", StringComparison.Ordinal) && !isJson) continue;
                var fi = new FileInfo(files[i]);
                items.Add(new Dictionary<string, object>
                {
                    { "name", fn },
                    { "path", fi.FullName },
                    { "size", fi.Length },
                    { "source", source },
                    { "modified", fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") }
                });
            }
        }

        public static Dictionary<string, object> FetchRelease(string repo, string tag)
        {
            if (string.IsNullOrWhiteSpace(repo) || !SafeRepo.IsMatch(repo.Trim()))
                throw new UserErrorException(400, "仓库格式必须为 owner/repo");
            repo = repo.Trim();

            string jsonText = null;
            string gh = ToolLocator.FindGh();
            if (!string.IsNullOrEmpty(gh))
            {
                int ec;
                string cmd = string.IsNullOrWhiteSpace(tag)
                    ? string.Format("release view --repo {0} --json tagName,name,publishedAt,assets", repo)
                    : string.Format("release view {0} --repo {1} --json tagName,name,publishedAt,assets", ToolLocator.QuoteArg(tag.Trim()), repo);
                string res = ToolLocator.RunProcess(gh, cmd, Program.HostRoot, null, null, out ec);
                if (ec == 0 && res.TrimStart().StartsWith("{"))
                    jsonText = res;
            }

            if (jsonText == null)
            {
                string api = string.IsNullOrWhiteSpace(tag)
                    ? string.Format("https://api.github.com/repos/{0}/releases/latest", repo)
                    : string.Format("https://api.github.com/repos/{0}/releases/tags/{1}", repo, Uri.EscapeDataString(tag.Trim()));
                try
                {
                    jsonText = HttpGetString(api);
                }
                catch (WebException wex)
                {
                    var resp = wex.Response as HttpWebResponse;
                    if (resp != null && resp.StatusCode == HttpStatusCode.NotFound && string.IsNullOrEmpty(gh))
                        throw new UserErrorException(404, "未找到 Release (404)：如仓库 " + repo + " 为私有仓库，请先安装并登录 gh CLI (`gh auth login`)");
                    throw;
                }
            }

            var ser = new JavaScriptSerializer();
            var parsed = ser.Deserialize<Dictionary<string, object>>(jsonText);
            return new Dictionary<string, object> { { "ok", true }, { "repo", repo }, { "release", parsed } };
        }

        public static Dictionary<string, object> DownloadAsset(Dictionary<string, object> body)
        {
            string repo = JsonHelp.Str(body, "repo", "as932256/softx-fido-yubikey5").Trim();
            string tag = JsonHelp.Str(body, "tag", "").Trim();
            string fileName = JsonHelp.Str(body, "name", "").Trim();
            string url = JsonHelp.Str(body, "url", "").Trim();

            if (!SafeRepo.IsMatch(repo)) throw new UserErrorException(400, "仓库格式非法");
            if (!SafeFile.IsMatch(fileName)) throw new UserErrorException(400, "文件名非法");

            string dest = Path.Combine(Program.DownloadsDir, fileName);
            string gh = ToolLocator.FindGh();
            bool downloaded = false;

            if (!string.IsNullOrEmpty(gh) && !string.IsNullOrEmpty(tag))
            {
                int ec;
                ToolLocator.RunProcess(gh,
                    string.Format("release download {0} --repo {1} --pattern {2} --dir {3} --clobber",
                        ToolLocator.QuoteArg(tag), repo, ToolLocator.QuoteArg(fileName), ToolLocator.QuoteArg(Program.DownloadsDir)),
                    Program.HostRoot, null, null, out ec);
                if (ec == 0 && File.Exists(dest)) downloaded = true;
            }

            if (!downloaded)
            {
                if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new UserErrorException(400, "缺少 gh CLI 或有效 GitHub 下载 URL");
                }
                HttpDownloadFile(url, dest);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "path", dest },
                { "name", fileName },
                { "size", new FileInfo(dest).Length }
            };
        }

        public static Dictionary<string, object> UploadLocalFile(HttpListenerRequest req)
        {
            string rawName = req.QueryString["name"] ?? req.Headers["X-File-Name"] ?? "";
            rawName = Path.GetFileName(rawName.Trim());
            if (string.IsNullOrWhiteSpace(rawName))
                throw new UserErrorException(400, "缺少文件名");

            string safeName = Regex.Replace(rawName, @"[^a-zA-Z0-9._-]+", "_").Trim('_');
            if (string.IsNullOrEmpty(safeName) || safeName.StartsWith(".", StringComparison.Ordinal))
                throw new UserErrorException(400, "文件名非法");

            string lower = safeName.ToLowerInvariant();
            if (!lower.EndsWith(".elf") && !lower.EndsWith(".uf2") && !lower.EndsWith(".json"))
                throw new UserErrorException(400, "仅支持上传 .elf、.uf2 或 .json 文件");

            const long MaxBytes = 64L * 1024 * 1024;
            if (req.ContentLength64 > MaxBytes)
                throw new UserErrorException(413, "文件过大（最大限制 64 MB）");

            Directory.CreateDirectory(Program.DownloadsDir);
            string dest = Path.Combine(Program.DownloadsDir, safeName);
            string tmp = dest + ".part." + Guid.NewGuid().ToString("N").Substring(0, 6);
            long total = 0;
            byte[] buf = new byte[65536];
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    int read;
                    while ((read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += read;
                        if (total > MaxBytes)
                            throw new UserErrorException(413, "文件超过 64 MB 限制");
                        fs.Write(buf, 0, read);
                    }
                }
                if (total <= 0)
                    throw new UserErrorException(400, "上传文件内容为空");
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "name", safeName },
                { "path", dest },
                { "size", total }
            };
        }

        public static Dictionary<string, object> InstallPicotoolFromRelease(string repo)
        {
            if (string.IsNullOrWhiteSpace(repo) || !SafeRepo.IsMatch(repo.Trim()))
                repo = "as932256/softx-fido-yubikey5";

            string dest = Path.Combine(Program.BinDir, "picotool.exe");
            string gh = ToolLocator.FindGh();
            if (!string.IsNullOrEmpty(gh))
            {
                int ec;
                ToolLocator.RunProcess(gh,
                    string.Format("release download win-tools-latest --repo {0} --pattern picotool-ecdsa-win64.exe --dir {1} --clobber",
                        repo, ToolLocator.QuoteArg(Program.BinDir)),
                    Program.HostRoot, null, null, out ec);
                string dl = Path.Combine(Program.BinDir, "picotool-ecdsa-win64.exe");
                if (ec == 0 && File.Exists(dl))
                {
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(dl, dest);
                    return new Dictionary<string, object> { { "ok", true }, { "path", dest } };
                }
            }

            string directUrl = string.Format("https://github.com/{0}/releases/download/win-tools-latest/picotool-ecdsa-win64.exe", repo);
            HttpDownloadFile(directUrl, dest);
            return new Dictionary<string, object> { { "ok", true }, { "path", dest } };
        }

        private static string HttpGetString(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "SoftX-FIDO-WebHost/1.0";
            req.Accept = "application/vnd.github+json";
            req.Timeout = 15000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static void HttpDownloadFile(string url, string dest)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "SoftX-FIDO-WebHost/1.0";
            req.Timeout = 60000;
            string tmp = dest + ".part";
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                s.CopyTo(fs);
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(tmp, dest);
        }
    }

    internal static class ApiRouter
    {
        public static object Dispatch(string method, string path, System.Collections.Specialized.NameValueCollection query, Dictionary<string, object> body)
        {
            if (method == "GET" && path == "/api/env")
            {
                string pico = ToolLocator.FindPicotool();
                string ossl = ToolLocator.FindOpenSsl();
                string node = ToolLocator.FindNode();
                string gh = ToolLocator.FindGh();
                string picoVer = "";
                if (!string.IsNullOrEmpty(pico))
                {
                    int ec;
                    picoVer = ToolLocator.RunProcess(pico, "version", Path.GetDirectoryName(pico), null, null, out ec);
                }
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "picotool", pico ?? "" },
                    { "picotoolVersion", picoVer },
                    { "openssl", ossl ?? "" },
                    { "node", node ?? "" },
                    { "gh", gh ?? "" },
                    { "hostRoot", Program.HostRoot },
                    { "embeddedPicotool", Program.HasEmbeddedPicotool }
                };
            }

            if (method == "POST" && path == "/api/system/open-folder")
            {
                string tgt = JsonHelp.Str(body, "target", "root").Trim().ToLowerInvariant();
                string dir = Program.HostRoot;
                if (tgt == "keys") dir = Program.KeysDir;
                else if (tgt == "output") dir = Program.OutputDir;
                else if (tgt == "downloads") dir = Program.DownloadsDir;
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", dir);
                return new Dictionary<string, object> { { "ok", true }, { "path", dir } };
            }

            if (method == "POST" && path == "/api/system/shutdown")
            {
                Program.TriggerShutdownAsync();
                return new Dictionary<string, object> { { "ok", true }, { "message", "服务正在退出" } };
            }

            if (method == "GET" && path == "/api/device/status")
                return PcScClient.GetDeviceStatus();

            if (method == "POST" && path == "/api/device/usb-caps")
                return PcScClient.SetUsbCapabilities(JsonHelp.Int(body, "mask", 0x023B), JsonHelp.Str(body, "unlockHex", ""));

            if (method == "POST" && path == "/api/device/phy")
                return PcScClient.UpdatePhy(body);

            if (method == "POST" && path == "/api/device/reboot")
                return PcScClient.Reboot(JsonHelp.Bool(body, "bootsel", false));

            if (method == "POST" && path == "/api/device/lock-page58")
                return PcScClient.LockPage58(JsonHelp.Bool(body, "dryRun", true), JsonHelp.Str(body, "confirm", ""));

            if (method == "POST" && path == "/api/device/rollback-require")
                return PcScClient.RollbackRequire(JsonHelp.Bool(body, "dryRun", true), JsonHelp.Str(body, "confirm", ""));

            if (method == "GET" && path == "/api/keys")
                return new Dictionary<string, object> { { "ok", true }, { "keys", KeyManager.ListKeys() } };

            if (method == "POST" && path == "/api/keys/generate")
                return KeyManager.GenerateKey(JsonHelp.Str(body, "name", ""), JsonHelp.Str(body, "passphrase", ""), JsonHelp.Bool(body, "overwrite", false));

            if (method == "POST" && path == "/api/keys/import")
                return KeyManager.ImportKey(JsonHelp.Str(body, "name", ""), JsonHelp.Str(body, "pem", ""), JsonHelp.Str(body, "passphrase", ""), JsonHelp.Bool(body, "overwrite", false));

            if (method == "GET" && path == "/api/files")
                return ReleaseClient.ListFiles();

            if (method == "GET" && path == "/api/releases")
                return ReleaseClient.FetchRelease(query["repo"] ?? "as932256/softx-fido-yubikey5", query["tag"] ?? "");

            if (method == "POST" && path == "/api/releases/download")
                return ReleaseClient.DownloadAsset(body);

            if (method == "POST" && path == "/api/tools/install-picotool")
                return ReleaseClient.InstallPicotoolFromRelease(JsonHelp.Str(body, "repo", "as932256/softx-fido-yubikey5"));

            if (method == "POST" && path == "/api/sign")
                return PicotoolSvc.SignArtifacts(body);

            if (method == "GET" && path == "/api/bootsel/status")
                return PicotoolSvc.GetBootselStatus();

            if (method == "POST" && path == "/api/bootsel/flash")
                return PicotoolSvc.FlashUf2(JsonHelp.Str(body, "uf2Path", ""), JsonHelp.Bool(body, "reboot", true));

            if (method == "GET" && path == "/api/secureboot/state")
                return PicotoolSvc.ReadSecureBootState();

            if (method == "POST" && path == "/api/secureboot/load-key")
                return PicotoolSvc.StageALoadKey(body);

            if (method == "POST" && path == "/api/secureboot/harden")
                return PicotoolSvc.StageBHarden(body);

            if (method == "POST" && path == "/api/secureboot/enable")
                return PicotoolSvc.StageCEnable(body);

            if (method == "POST" && path == "/api/secureboot/lock")
                return PicotoolSvc.StageDLock(body);

            if (method == "POST" && path == "/api/otp/burn")
                return PicotoolSvc.Stage2BurnPage58(body);

            throw new UserErrorException(404, "Unknown API endpoint: " + method + " " + path);
        }
    }
}

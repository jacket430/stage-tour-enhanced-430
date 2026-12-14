using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace StageTourEnhanced.Launcher
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    sealed class GameInstall
    {
        public const string AppId = "4452700";
        public const string ExeName = "StageTour.exe";
        public string Dir;

        public string DoorstopIni { get { return Path.Combine(Dir, "doorstop_config.ini"); } }
        public string BepInExDir { get { return Path.Combine(Dir, "BepInEx"); } }
        public string PluginDll { get { return Path.Combine(BepInExDir, "plugins", "StageTourEnhanced", "StageTourEnhanced.dll"); } }
        public string DataDir { get { return Path.Combine(BepInExDir, "StageTourEnhanced"); } }
        public string ConfigFile { get { return Path.Combine(BepInExDir, "config", "com.reuben.stagetourenhanced.cfg"); } }
        public string SongsDir { get { return Path.Combine(Dir, "CustomSongs"); } }
        public string StateFile { get { return Path.Combine(DataDir, "launcher-state.txt"); } }

        public bool Exists { get { return Dir != null && File.Exists(Path.Combine(Dir, ExeName)); } }
        public bool LoaderInstalled { get { return File.Exists(Path.Combine(Dir, "winhttp.dll")) && Directory.Exists(Path.Combine(BepInExDir, "core")); } }
        public bool ModInstalled { get { return File.Exists(PluginDll); } }

        public bool ModdedEnabled
        {
            get
            {
                if (!File.Exists(DoorstopIni)) return false;
                var m = Regex.Match(File.ReadAllText(DoorstopIni), @"(?im)^\s*enabled\s*=\s*(\w+)");
                return m.Success && m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                var text = File.ReadAllText(DoorstopIni);
                text = Regex.Replace(text, @"(?im)^(\s*enabled\s*=\s*)\w+", "${1}" + (value ? "true" : "false"));
                File.WriteAllText(DoorstopIni, text);
            }
        }

        public string ModVersion
        {
            get
            {
                try { return ModInstalled ? AssemblyName.GetAssemblyName(PluginDll).Version.ToString(3) : null; }
                catch { return "?"; }
            }
        }

        public string GameBuild()
        {
            var ga = Path.Combine(Dir, "GameAssembly.dll");
            if (!File.Exists(ga)) return null;
            using (var fs = File.OpenRead(ga))
            using (var sha = SHA1.Create())
            {
                var buf = new byte[1 << 20];
                int n = fs.Read(buf, 0, buf.Length);
                sha.TransformBlock(buf, 0, n, null, 0);
                if (fs.Length > buf.Length) { fs.Seek(-buf.Length, SeekOrigin.End); n = fs.Read(buf, 0, buf.Length); }
                sha.TransformFinalBlock(buf, 0, n);
                return fs.Length.ToString() + "-" + BitConverter.ToString(sha.Hash, 0, 6).Replace("-", "").ToLowerInvariant();
            }
        }

        public string RecordedBuild()
        {
            try { return File.Exists(StateFile) ? File.ReadAllText(StateFile).Trim() : null; } catch { return null; }
        }

        public void RecordBuild()
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(StateFile, GameBuild() ?? "");
        }

        static readonly string[] PirateMarkers =
        {
            "steam_emu.ini", "steam_api64.cdx", "steam_api64_o.dll", "steam_api_o.dll", "steam_interfaces.txt", "local_save.txt",
            "SmartSteamEmu.ini", "SmartSteamEmu64.dll", "cream_api.ini", "OnlineFix.ini", "OnlineFix64.dll", "CODEX.ini", "ALI213.ini",
            "3DMGAME.ini", "valve.ini", "hlm.ini", "EMPRESS.ini", "Goldberg.ini", "steamclient_loader.exe", "ColdClientLoader.ini",
        };
        static readonly string[] PirateFolders = { "steam_settings", "SmartSteamEmu", "Goldberg", "CODEX", "EMPRESS" };

        public string OwnershipProblem()
        {
            if (!Exists) return "Stage Tour wasn't found.";
            if (!SteamOwnsInstall()) return "Stage Tour Enhanced only works with a copy of Stage Tour installed through Steam.";
            foreach (var dir in new[] { Dir, Path.Combine(Dir, "StageTour_Data", "Plugins", "x86_64") })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in PirateMarkers)
                    if (File.Exists(Path.Combine(dir, f))) return "This copy of Stage Tour doesn't look like a genuine Steam install, so the mod can't be used with it.";
                foreach (var d in PirateFolders)
                    if (Directory.Exists(Path.Combine(dir, d))) return "This copy of Stage Tour doesn't look like a genuine Steam install, so the mod can't be used with it.";
            }
            return null;
        }

        /// True when the launcher runs under Wine (Linux / Steam Deck).
        public static bool UnderWine
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Wine")) if (k != null) return true;
                    using (var k = Registry.LocalMachine.OpenSubKey(@"Software\Wine")) if (k != null) return true;
                }
                catch { }
                return Environment.GetEnvironmentVariable("WINEPREFIX") != null;
            }
        }

        bool SteamOwnsInstall()
        {
            try
            {
                var common = Directory.GetParent(Dir);
                var steamapps = common != null ? common.Parent : null;
                if (steamapps == null || !File.Exists(Path.Combine(steamapps.FullName, "appmanifest_" + AppId + ".acf"))) return false;
                // Linux Steam doesn't write to Wine's registry, so there the install manifest is the check here.
                // (The mod checks ownership with Steam itself when the game starts either way.)
                if (UnderWine) return true;
                var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\Apps\" + AppId);
                return key != null;
            }
            catch { return false; }
        }

        public static string FindSteamGame()
        {
            var steamRoots = new List<string>();
            foreach (var key in new[] { @"HKEY_CURRENT_USER\Software\Valve\Steam", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam" })
            {
                try
                {
                    var v = (Registry.GetValue(key, "SteamPath", null) ?? Registry.GetValue(key, "InstallPath", null)) as string;
                    if (!string.IsNullOrEmpty(v)) steamRoots.Add(v.Replace('/', '\\'));
                }
                catch { }
            }
            steamRoots.Add(@"C:\Program Files (x86)\Steam");
            foreach (var root in steamRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var libs = new List<string> { root };
                var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
                foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var acf = Path.Combine(lib, "steamapps", "appmanifest_" + AppId + ".acf");
                    string dir = null;
                    if (File.Exists(acf))
                    {
                        var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"");
                        if (m.Success) dir = Path.Combine(lib, "steamapps", "common", m.Groups[1].Value);
                    }
                    if (dir == null) dir = Path.Combine(lib, "steamapps", "common", "STAGE TOUR");
                    if (File.Exists(Path.Combine(dir, ExeName))) return dir;
                }
            }
            return null;
        }
    }

    sealed class SongInfo
    {
        public string Path, Name, Artist, Charter, Album, Genre, Year, Kind, Error;
        /// Rock Band CON package songs: the cover's path inside the package, and how many songs the package holds.
        public string ConArt; public int PackSongs;
        public long LengthMs;
        public string Length { get { return LengthMs > 0 ? TimeSpan.FromMilliseconds(LengthMs).ToString(@"m\:ss") : ""; } }
        public string SortKey { get { var n = (Name ?? "").TrimStart(); return n.StartsWith("the ", StringComparison.OrdinalIgnoreCase) ? n.Substring(4) : n; } }

        Image _art; bool _artTried;

        public Image Art
        {
            get
            {
                if (_artTried) return _art;
                _artTried = true;
                try
                {
                    byte[] bytes = null;
                    if (Kind == "CON")
                    {
                        if (ConArt != null) bytes = StageTourEnhanced.Charts.XboxImage.ToPng(StageTourEnhanced.Charts.ConPackage.Open(Path).Read(ConArt), true);
                    }
                    else if (Kind == ".sng") bytes = ReadSngFile(Path, new[] { "album.png", "album.jpg", "album.jpeg" });
                    else
                        foreach (var n in new[] { "album.png", "album.jpg", "album.jpeg" })
                        {
                            var f = System.IO.Path.Combine(Path, n);
                            if (File.Exists(f)) { bytes = File.ReadAllBytes(f); break; }
                        }
                    if (bytes != null) using (var ms = new MemoryStream(bytes)) _art = new Bitmap(Image.FromStream(ms));
                }
                catch { _art = null; }
                return _art;
            }
        }

        static byte[] ReadSngFile(string file, string[] names)
        {
            using (var fs = File.OpenRead(file))
            using (var br = new BinaryReader(fs, Encoding.UTF8))
            {
                if (Encoding.ASCII.GetString(br.ReadBytes(6)) != "SNGPKG") return null;
                br.ReadUInt32(); var mask = br.ReadBytes(16);
                long metaLen = (long)br.ReadUInt64(); fs.Seek(metaLen, SeekOrigin.Current);
                br.ReadUInt64(); ulong count = br.ReadUInt64();
                for (ulong i = 0; i < count && i < 4096; i++)
                {
                    string name = Encoding.UTF8.GetString(br.ReadBytes(br.ReadByte()));
                    long size = (long)br.ReadUInt64(), offset = (long)br.ReadUInt64();
                    if (!names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) || size > 30 * 1024 * 1024) continue;
                    long back = fs.Position;
                    fs.Seek(offset, SeekOrigin.Begin);
                    var data = br.ReadBytes((int)size);
                    for (int k = 0; k < data.Length; k++) data[k] ^= (byte)(mask[k & 15] ^ (k & 0xFF));
                    fs.Seek(back, SeekOrigin.Begin);
                    return data;
                }
            }
            return null;
        }

        /// Every song in a Rock Band CON package (any that can't be read become one entry with an Error).
        public static List<SongInfo> ReadCon(string path)
        {
            var list = new List<SongInfo>();
            try
            {
                var pkg = StageTourEnhanced.Charts.ConPackage.Open(path);
                var dta = pkg.Find("songs/songs.dta");
                if (dta == null) throw new InvalidDataException("no songs/songs.dta in this package");
                foreach (var rb in StageTourEnhanced.Charts.RbSong.ReadAll(pkg.Read(dta.Name)))
                {
                    if (!pkg.Has(rb.MidiPath)) continue;
                    var s = new SongInfo { Path = path, Kind = "CON" };
                    s.Name = StripTags(rb.Name); s.Artist = StripTags(rb.Artist); s.Charter = StripTags(rb.Charter);
                    s.Album = rb.Album; s.Genre = rb.Genre; s.Year = rb.Year > 0 ? rb.Year.ToString() : "";
                    s.LengthMs = rb.LengthMs;
                    s.ConArt = pkg.Has(rb.ArtPath) ? rb.ArtPath : null;
                    if (!pkg.Has(rb.MoggPath)) s.Error = "no audio in the package";
                    else
                    {
                        var head = pkg.ReadStart(rb.MoggPath, 8);
                        if (head.Length < 8 || BitConverter.ToInt32(head, 0) != 0x0A) s.Error = "encrypted audio (official DLC): can't be played";
                    }
                    list.Add(s);
                }
                if (list.Count == 0) throw new InvalidDataException("no playable songs in this package");
            }
            catch (Exception e) { list.Clear(); list.Add(new SongInfo { Path = path, Kind = "CON", Name = System.IO.Path.GetFileName(path), Error = e.Message }); }
            foreach (var s in list) s.PackSongs = list.Count;
            return list;
        }

        static readonly HashSet<string> NotCon = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".ogg", ".opus", ".mp3", ".wav", ".flac", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ini", ".mid", ".midi",
            ".chart", ".txt", ".json", ".dta", ".mogg", ".mp4", ".webm", ".avi", ".mkv", ".zip", ".rar", ".7z", ".exe", ".dll",
            ".db", ".bak", ".lnk", ".cfg", ".xml", ".pdf", ".md", ".html", ".url", ".milo_xbox", ".png_xbox", ".rba", ".pkg", ".sng",
        };

        public static bool IsCon(string file)
        {
            return !NotCon.Contains(System.IO.Path.GetExtension(file)) && StageTourEnhanced.Charts.ConPackage.LooksLikeCon(file);
        }

        public static SongInfo Read(string path)
        {
            var s = new SongInfo { Path = path };
            try
            {
                Dictionary<string, string> meta;
                if (File.Exists(path)) { s.Kind = ".sng"; meta = ReadSngMetadata(path); }
                else
                {
                    s.Kind = "folder";
                    var ini = System.IO.Path.Combine(path, "song.ini");
                    meta = File.Exists(ini) ? ReadIni(ini) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                s.Name = Get(meta, "name") ?? (s.Kind == ".sng" ? System.IO.Path.GetFileNameWithoutExtension(path) : System.IO.Path.GetFileName(path.TrimEnd('\\', '/')));
                s.Artist = Get(meta, "artist") ?? "";
                s.Charter = Get(meta, "charter") ?? Get(meta, "frets") ?? "";
                s.Album = Get(meta, "album") ?? "";
                s.Genre = Get(meta, "genre") ?? "";
                s.Year = Get(meta, "year") ?? "";
                long ms; if (long.TryParse(Get(meta, "song_length") ?? "", out ms)) s.LengthMs = ms;
                s.Name = StripTags(s.Name); s.Artist = StripTags(s.Artist); s.Charter = StripTags(s.Charter);
            }
            catch (Exception e) { s.Error = e.Message; s.Name = System.IO.Path.GetFileName(path); }
            return s;
        }

        static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) && v.Trim().Length > 0 ? v.Trim() : null; }
        static string StripTags(string s) { return Regex.Replace(s ?? "", "<[^>]+>", ""); }

        static Dictionary<string, string> ReadIni(string file)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in ReadText(file).Split('\n'))
            {
                var line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith("[") || line.StartsWith(";")) continue;
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return d;
        }

        // Same as the mod: UTF-16 with a byte order mark, else UTF-8, else Latin-1 (older song.ini files).
        static string ReadText(string file)
        {
            var b = File.ReadAllBytes(file);
            if (b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF))) return File.ReadAllText(file);
            int start = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? 3 : 0;
            try { return new UTF8Encoding(false, true).GetString(b, start, b.Length - start); }
            catch (DecoderFallbackException) { return Encoding.GetEncoding(28591).GetString(b, start, b.Length - start); }
        }

        static Dictionary<string, string> ReadSngMetadata(string file)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var br = new BinaryReader(File.OpenRead(file), Encoding.UTF8))
            {
                if (Encoding.ASCII.GetString(br.ReadBytes(6)) != "SNGPKG") throw new InvalidDataException("not a .sng file");
                br.ReadUInt32(); br.ReadBytes(16); br.ReadUInt64();
                ulong count = br.ReadUInt64();
                for (ulong i = 0; i < count && i < 4096; i++)
                {
                    var k = Encoding.UTF8.GetString(br.ReadBytes(br.ReadInt32()));
                    var v = Encoding.UTF8.GetString(br.ReadBytes(br.ReadInt32()));
                    d[k] = v;
                }
            }
            return d;
        }

        public static bool IsSongFolder(string dir)
        {
            return File.Exists(System.IO.Path.Combine(dir, "notes.chart")) || File.Exists(System.IO.Path.Combine(dir, "notes.mid"));
        }

        public static List<SongInfo> Scan(IEnumerable<string> roots)
        {
            var list = new List<SongInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                try { if (!Directory.Exists(root)) continue; } catch { continue; }
                // Walk one folder at a time: a folder we can't open (no permission, path too long, a broken
                // link) is skipped on its own instead of stopping the whole scan.
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var dir = stack.Pop();
                    string[] files, dirs;
                    try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
                    catch { continue; }
                    foreach (var f in files)
                    {
                        if (f.EndsWith(".sng", StringComparison.OrdinalIgnoreCase)) { if (seen.Add(f)) list.Add(Read(f)); }
                        else if (IsCon(f) && seen.Add(f)) list.AddRange(ReadCon(f));
                    }
                    bool isSong = false;
                    foreach (var f in files)
                    {
                        var n = System.IO.Path.GetFileName(f);
                        if (n.Equals("notes.chart", StringComparison.OrdinalIgnoreCase) || n.Equals("notes.mid", StringComparison.OrdinalIgnoreCase)) { isSong = true; break; }
                    }
                    if (isSong && seen.Add(dir)) list.Add(Read(dir));
                    foreach (var d in dirs) stack.Push(d);
                }
            }
            return list.OrderBy(s => s.SortKey ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Artist ?? "", StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    static class Shell
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT { public IntPtr hwnd; public uint wFunc; public string pFrom; public string pTo; public ushort fFlags; public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string lpszProgressTitle; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        public static bool Recycle(string path)
        {
            var op = new SHFILEOPSTRUCT { wFunc = 3 , pFrom = path + "\0\0", fFlags = 0x40  | 0x10  | 0x0400  };
            return SHFileOperation(ref op) == 0;
        }

        public static void Open(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception e) { MessageBox.Show(e.Message, "Stage Tour Enhanced"); }
        }

        public static void CopyDir(string from, string to, Func<string, bool> skip = null)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from))
            {
                if (skip != null && skip(f)) continue;
                File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            }
            foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)), skip);
        }
    }
}

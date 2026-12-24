using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;

namespace BlueAux
{
    // Keeps BlueAux up to date from GitHub: looks at the latest release (never a pre-release) soon after start
    // and every hour, downloads its BlueAux.exe when it's newer, and swaps it in once nothing is playing.
    // Windows lets a running .exe be renamed, so the new one takes its place and the old one is deleted
    // at the next start. A copy of the old one stays in the settings folder: it starts the new version and
    // puts itself back if that one doesn't get going (Watch).
    public sealed class Updater
    {
        const string LatestUrl = "https://api.github.com/repos/HobaOwO/BlueAux/releases/latest";
        const string DownloadPrefix = AppInfo.RepoUrl + "/releases/download/";
        // GitHub allows 60 unauthenticated checks an hour per address, so hourly is far from its limit.
        static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);

        readonly AppSettings settings;
        readonly Dispatcher ui;
        readonly Func<bool> busy;
        readonly Action<string, string> restart;
        DateTime nextCheck = DateTime.UtcNow.AddMinutes(1);
        bool checking, gaveUp;
        string ready, readyVersion;

        // What the last check found, for Settings ("Checking...", "You have the latest version").
        public string Status { get; private set; }
        public event Action StatusChanged;

        static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }
        static string Previous { get { return Path.Combine(AppSettings.Folder, "BlueAux.previous.exe"); } }
        static string Download { get { return Path.Combine(AppSettings.Folder, "BlueAux.update.exe"); } }

        // auto: check and install by itself (off for the UI test). busy: true while swapping would interrupt
        // something. restart: start this .exe with these arguments and quit.
        public Updater(AppSettings settings, Dispatcher ui, bool auto, Func<bool> busy, Action<string, string> restart)
        {
            this.settings = settings;
            this.ui = ui;
            this.busy = busy;
            this.restart = restart;
            // Replacing a test build by itself would throw away what's being tested; "Check for updates" still works.
            if (!auto || AppInfo.IsTestBuild) return;
            TryDelete(Exe + ".old");
            TryDelete(Download);
            new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (s, e) => Tick(), ui).Start();
        }

        void Tick()
        {
            if (!settings.AutoUpdate || gaveUp || checking) return;
            if (ready != null)
            {
                if (!busy()) Apply();
                return;
            }
            if (DateTime.UtcNow < nextCheck) return;
            StartCheck(false);
        }

        // The "Check for updates" button: look now, and install straight away if there's a newer one.
        public void CheckNow()
        {
            if (checking) return;
            if (ready != null) Apply();
            else StartCheck(true);
        }

        void StartCheck(bool installNow)
        {
            nextCheck = DateTime.UtcNow + CheckEvery;
            checking = true;
            if (installNow) SetStatus("Checking for updates...");
            // A version that didn't start here is only tried again when asked for.
            string skip = installNow ? null : settings.SkippedUpdate;
            Task.Run(() => Check(skip)).ContinueWith(t => ui.BeginInvoke(new Action(() =>
            {
                checking = false;
                if (t.IsFaulted)
                {
                    Log.Info("Couldn't check for updates: {0}", t.Exception.GetBaseException().Message);
                    if (installNow) SetStatus("Couldn't check for updates. Are you online?");
                }
                else if (t.Result == null)
                {
                    if (installNow) SetStatus("You have the latest version (" + AppInfo.Version + ").");
                }
                else
                {
                    ready = Download;
                    readyVersion = t.Result;
                    Log.Info("BlueAux {0} downloaded", readyVersion);
                    if (installNow) Apply();
                    else SetStatus("Version " + readyVersion + " installs when nothing is playing.");
                }
            })));
        }

        void SetStatus(string text)
        {
            Status = text;
            var handler = StatusChanged;
            if (handler != null) handler();
        }

        // Returns the new version once its .exe is downloaded, or null when this one is the latest.
        static string Check(string skip)
        {
            var release = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(
                System.Text.Encoding.UTF8.GetString(Get(LatestUrl, 10000)));
            string tag = release["tag_name"] as string ?? "";
            Version latest, current = new Version(AppInfo.Version);
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out latest) || latest <= current || latest.ToString() == skip) return null;

            foreach (Dictionary<string, object> asset in (object[])release["assets"])
            {
                string url = asset["browser_download_url"] as string;
                if (!string.Equals(asset["name"] as string, "BlueAux.exe", StringComparison.OrdinalIgnoreCase)) continue;
                // Only from this repository's own releases, over https.
                if (url == null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
                byte[] exe = Get(url, 120000);
                object digest;
                asset.TryGetValue("digest", out digest);
                if (!LooksLikeExe(exe) || !MatchesDigest(exe, digest as string)) throw new InvalidDataException("the downloaded BlueAux.exe is damaged");
                File.WriteAllBytes(Download, exe);
                return latest.ToString();
            }
            return null;
        }

        static bool LooksLikeExe(byte[] data)
        {
            return data.Length > 100 * 1024 && data[0] == 'M' && data[1] == 'Z';
        }

        // GitHub lists each file's checksum ("sha256:<hex>"). A download cut short mustn't replace a working copy,
        // which couldn't update itself out of that again.
        internal static bool MatchesDigest(byte[] data, string digest)
        {
            if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal)) return true;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return string.Equals(BitConverter.ToString(sha.ComputeHash(data)).Replace("-", ""), digest.Substring(7), StringComparison.OrdinalIgnoreCase);
        }

        void Apply()
        {
            string exe = Exe, old = exe + ".old";
            try
            {
                TryDelete(old);
                // Written, not copied: a copy keeps the "downloaded from the internet" mark, and Windows would ask about it.
                File.WriteAllBytes(Previous, File.ReadAllBytes(exe));
                File.Move(exe, old);
                try
                {
                    File.Copy(ready, exe);
                }
                catch
                {
                    File.Move(old, exe);
                    throw;
                }
            }
            catch (Exception ex)
            {
                // Usually a folder Windows protects (Program Files): leave it to the user.
                gaveUp = true;
                Log.Error("Couldn't install BlueAux " + readyVersion + " (get it from GitHub instead)", ex);
                SetStatus("Couldn't install version " + readyVersion + " here. Download it from GitHub instead.");
                return;
            }
            Log.Info("Installed BlueAux {0}; restarting", readyVersion);
            SetStatus("Installing version " + readyVersion + "...");
            restart(Previous, string.Format("--watch-update \"{0}\" {1} {2}", exe, readyVersion, Process.GetCurrentProcess().Id));
        }

        const string StartedEvent = "Local\\" + AppInfo.Id + ".UpdateStarted";
        // Cold starts on a slow PC take a while; a working version reports after 10 s of running (App).
        const int StartTimeoutMs = 120000;

        // Runs in the kept copy of the old version, with no window: starts the new one, and if it crashes, won't
        // run or hangs before it reports in, puts the old one back and starts that.
        public static int Watch(string exe, string version, int oldProcess, bool minimized)
        {
            string hidden = minimized ? " --minimized" : "";
            try
            {
                using (var old = Process.GetProcessById(oldProcess)) old.WaitForExit(30000);
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
            if (StartsWell(exe, "--updated" + hidden)) return 0;

            for (int i = 0; ; i++)
            {
                try
                {
                    // Completely written before the bad one goes, so there's always a whole BlueAux.exe or its .old.
                    File.WriteAllBytes(exe + ".old", File.ReadAllBytes(Exe));
                    File.Delete(exe);
                    File.Move(exe + ".old", exe);
                    Start(exe, "--rolled-back " + version + hidden).Dispose();
                    return 0;
                }
                catch (Exception ex)
                {
                    // A virus scanner can hold a file for a moment.
                    if (i < 20)
                    {
                        System.Threading.Thread.Sleep(500);
                        continue;
                    }
                    System.Windows.MessageBox.Show("Version " + version + " didn't start, and the previous one couldn't be put back (" + ex.Message.Trim()
                        + ").\n\nDownload BlueAux again from " + AppInfo.RepoUrl + "/releases", AppInfo.Name);
                    return 1;
                }
            }
        }

        static bool StartsWell(string exe, string args)
        {
            using (var started = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, StartedEvent))
            {
                try
                {
                    using (var process = Start(exe, args))
                    {
                        var clock = Stopwatch.StartNew();
                        while (!process.HasExited && clock.ElapsedMilliseconds < StartTimeoutMs)
                            if (started.WaitOne(250)) return true;
                        if (started.WaitOne(0)) return true;
                        if (!process.HasExited)
                        {
                            process.Kill();
                            process.WaitForExit(5000);
                        }
                    }
                }
                catch (Exception)
                {
                    // Windows can't run the file, or it ended in between.
                }
                return started.WaitOne(0);
            }
        }

        static Process Start(string exe, string args)
        {
            return Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false });
        }

        // The new version works (or was closed normally): the old copy can stop watching.
        public static void ReportStarted()
        {
            try
            {
                using (var started = System.Threading.EventWaitHandle.OpenExisting(StartedEvent)) started.Set();
            }
            catch
            {
                // Not started by an update.
            }
        }

        // This is the old version again, because the new one didn't start.
        public void RolledBack(string version)
        {
            settings.SkippedUpdate = version;
            settings.Save();
            Log.Info("BlueAux {0} didn't start properly, so {1} is back", version, AppInfo.Version);
            SetStatus("Version " + version + " didn't start properly here, so BlueAux went back to " + AppInfo.Version + ".");
        }

        static byte[] Get(string url, int timeoutMs)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            request.UserAgent = AppInfo.Name + "/" + AppInfo.Version;
            request.Accept = "application/vnd.github+json, application/octet-stream";
            using (var response = request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                return memory.ToArray();
            }
        }

        static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }
    }
}

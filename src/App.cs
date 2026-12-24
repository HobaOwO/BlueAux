using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace BlueAux
{
    public static class Program
    {
        const string MutexName = "Local\\" + AppInfo.Id + ".SingleInstance";
        const string ShowEventName = "Local\\" + AppInfo.Id + ".Show";
        public static bool UiTest;

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--make-icon")
            {
                IconFactory.SaveIco(args[1]);
                return 0;
            }
            // The old version, watching over an update (Updater.Watch).
            int oldProcess;
            if (args.Length >= 4 && args[0] == "--watch-update" && int.TryParse(args[3], out oldProcess))
                return Updater.Watch(args[1], args[2], oldProcess, args.Contains("--minimized"));
            if (args.Contains("--self-check")) return SelfCheck.Run(args.Last());
            // Hidden test switches: a CoPlay host or guest with no window and no single-instance lock (CoPlayDebug).
            if (args.Length >= 1 && args[0].StartsWith("--coplay-")) return CoPlayDebug.Run(args);

            // Hidden test switch: the window without the phone engine, next to the normal app (CoPlay UI tests).
            UiTest = args.Contains("--ui-test");
            bool createdNew;
            using (var mutex = new Mutex(true, MutexName + (UiTest ? ".Test" : ""), out createdNew))
            {
                // Just updated: the old copy is still closing; wait for it rather than wake it.
                string rolledBack = args.SkipWhile(a => a != "--rolled-back").Skip(1).FirstOrDefault();
                if (!createdNew && (args.Contains("--updated") || rolledBack != null))
                {
                    try
                    {
                        createdNew = mutex.WaitOne(TimeSpan.FromSeconds(20));
                    }
                    catch (AbandonedMutexException)
                    {
                        createdNew = true;
                    }
                }
                if (!createdNew)
                {
                    // Already running (probably in the tray): just bring that one up.
                    try
                    {
                        using (var show = EventWaitHandle.OpenExisting(ShowEventName + (UiTest ? ".Test" : ""))) show.Set();
                    }
                    catch
                    {
                    }
                    return 0;
                }

                using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName + (UiTest ? ".Test" : "")))
                {
                    var app = new App(args.Contains("--minimized"), args.Contains("--updated"), rolledBack, showEvent);
                    return app.Run();
                }
            }
        }
    }

    public sealed class App : Application
    {
        readonly bool startHidden;
        readonly bool justUpdated;
        // The version that was just undone because it didn't start (null otherwise).
        readonly string rolledBack;
        readonly EventWaitHandle showEvent;
        AppSettings settings;
        ReceiverEngine engine;
        MainViewModel viewModel;
        CoPlaySession coPlay;
        // Only exists while it's on screen; closing it to the tray throws it away to save memory.
        MainWindow window;
        TrayIcon tray;
        ResourceDictionary styles;
        DispatcherTimer trimTimer;
        bool keepingAwake;
        bool exiting;

        public App(bool startHidden, bool justUpdated, string rolledBack, EventWaitHandle showEvent)
        {
            this.startHidden = startHidden;
            this.justUpdated = justUpdated;
            this.rolledBack = rolledBack;
            this.showEvent = showEvent;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            AppSettings.MoveFromOldFolder();
            Directory.CreateDirectory(AppSettings.Folder);
            Log.Init(AppSettings.Folder);
            DispatcherUnhandledException += (s, args) =>
            {
                Log.Error("Unexpected error", args.Exception);
                args.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                if (ex != null) Log.Error("Fatal error", ex);
            };
            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                Log.Error("Background error", args.Exception);
                args.SetObserved();
            };

            settings = AppSettings.Load();
            AutoStart.Repair();
            // Windows only does this for apps that have been running at least a minute, so no restart loops.
            Native.RegisterApplicationRestart("--minimized", Native.RestartNoPatch | Native.RestartNoReboot);
            Motion.Initialize(settings);
            styles = (ResourceDictionary)Xaml.Load("Styles.xaml");
            Resources.MergedDictionaries.Add(styles);
            Theme.Initialize(this, settings);
            Motion.Changed += ReloadUi;

            engine = new ReceiverEngine(Dispatcher, settings);
            coPlay = new CoPlaySession(settings, Dispatcher);
            // Updates by itself never mid-song, mid-CoPlay, or while someone is using the window.
            var updater = new Updater(settings, Dispatcher, !Program.UiTest,
                () => engine.PlayedRecently || coPlay.Mode != CoPlaySession.Modes.Off || (window != null && window.IsActive),
                RestartForUpdate);
            viewModel = new MainViewModel(engine, settings, coPlay, updater);
            Log.Written += entry => Dispatcher.BeginInvoke(new Action(() => viewModel.AddLogEntry(entry)));
            tray = new TrayIcon(engine, settings, ShowMainWindow, ExitApp);
            Theme.Changed += tray.Update;
            trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            trimTimer.Tick += (s, args) =>
            {
                trimTimer.Stop();
                if (window == null && !exiting) Native.TrimMemory();
            };

            engine.Changed += OnEngineChanged;
            // "Played recently" runs out with time, not with an engine change.
            engine.Ticked += OnEngineChanged;
            engine.IdleChanged += idle =>
            {
                if (idle) TrimMemorySoon();
            };
            // Clicking the "connected" notification rebuilds the connection: the quickest way out of
            // "connected but no sound" when the automatic check can't tell.
            engine.DeviceConnected += session => Notify(
                session.DisplayName + " connected",
                "Its audio now plays on this PC. No sound? Press play, then click here.",
                () => session.FixCommand.Execute(null));
            engine.DeviceDisconnected += (session, willReconnect) => Notify(
                session.DisplayName + " disconnected",
                willReconnect ? "It will reconnect by itself when it's back in range." : "Press Connect when you want it back.",
                null);
            if (!Program.UiTest) engine.Start();
            if (justUpdated)
            {
                Log.Info("Updated to {0} {1}", AppInfo.Name, AppInfo.Version);
                Notify(AppInfo.Name + " updated", "You now have version " + AppInfo.Version + ".", null);
            }

            if (rolledBack != null)
            {
                updater.RolledBack(rolledBack);
                Notify(AppInfo.Name + " undid an update", "Version " + rolledBack + " didn't start properly, so you're back on " + AppInfo.Version + ".", null);
            }
            coPlay.GuestAsked += name => Notify(name + " wants to play along", "Click to let it in or not.", ShowMainWindow);
            // Still running after 10 s: tells the old version that this update works.
            var working = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            working.Tick += (s, args) =>
            {
                working.Stop();
                Updater.ReportStarted();
            };
            working.Start();

            var listener = new Thread(ListenForShowRequests) { IsBackground = true, Name = "Show listener" };
            listener.Start();

            if (!startHidden) ShowMainWindow();
            else TrimMemorySoon();
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            base.OnSessionEnding(e);
            Cleanup();
        }

        void ListenForShowRequests()
        {
            try
            {
                while (showEvent.WaitOne()) Dispatcher.BeginInvoke(new Action(ShowMainWindow));
            }
            catch
            {
            }
        }

        void ShowMainWindow()
        {
            if (exiting) return;
            if (window == null)
            {
                window = new MainWindow(viewModel, settings, ExitApp);
                window.Closed += OnWindowClosed;
            }
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            // A moment on top brings it in front of everything; then back to the setting.
            window.Topmost = true;
            window.Topmost = settings.AlwaysOnTop;
        }

        // Styles.xaml bakes the animation durations in when it loads, so turning animations on or off
        // loads it again and rebuilds the view (the window is small, and is rebuilt on every reopen anyway).
        void ReloadUi()
        {
            // The switch that changed the setting is part of the view about to go; rebuild once it's done.
            Dispatcher.BeginInvoke(new Action(ReloadUiNow));
        }

        void ReloadUiNow()
        {
            var fresh = (ResourceDictionary)Xaml.Load("Styles.xaml");
            var merged = Resources.MergedDictionaries;
            int index = merged.IndexOf(styles);
            if (index >= 0) merged[index] = fresh;
            else merged.Add(fresh);
            styles = fresh;
            if (window != null) window.ReloadView();
        }

        void OnWindowClosed(object sender, EventArgs e)
        {
            var closed = (MainWindow)sender;
            closed.Closed -= OnWindowClosed;
            if (window == closed) window = null;
            viewModel.IsSettingsOpen = false;
            viewModel.IsMoreOpen = false;
            if (!exiting && !settings.ToldAboutTray)
            {
                // Only once: people expect closing to quit, so say where it went.
                settings.ToldAboutTray = true;
                settings.Save();
                tray.ShowBalloon(AppInfo.Name + " is still running", "It waits here in the tray so your phone can connect any time. Right-click the icon to exit.", null);
            }
            TrimMemorySoon();
        }

        // Give WPF a moment to let go of the window before handing memory back.
        void TrimMemorySoon()
        {
            trimTimer.Stop();
            trimTimer.Start();
        }

        void OnEngineChanged()
        {
            tray.Update();
            bool wantAwake = settings.KeepAwake && engine.PlayedRecently;
            if (wantAwake == keepingAwake) return;
            keepingAwake = wantAwake;
            Native.SetThreadExecutionState(wantAwake ? Native.EsContinuous | Native.EsSystemRequired : Native.EsContinuous);
        }

        void Notify(string title, string text, Action onClick)
        {
            if (!settings.Notifications) return;
            if (window != null && window.IsVisible && window.IsActive) return;
            tray.ShowBalloon(title, text, onClick);
        }

        void ExitApp()
        {
            if (exiting) return;
            Log.Info("{0} closed", AppInfo.Name);
            Cleanup();
            if (window != null)
            {
                window.AllowClose = true;
                window.Close();
            }
            Shutdown();
        }

        void RestartForUpdate(string exe, string args)
        {
            string hidden = window != null && window.IsVisible ? "" : " --minimized";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args + hidden) { UseShellExecute = false }).Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("Couldn't start the copy that watches the update; starting the new version without it", ex);
                System.Diagnostics.Process.Start(System.Reflection.Assembly.GetExecutingAssembly().Location, "--updated" + hidden);
            }
            ExitApp();
        }

        void Cleanup()
        {
            if (exiting) return;
            exiting = true;
            Updater.ReportStarted();
            coPlay.Stop();
            engine.Shutdown();
            tray.Dispose();
            Native.SetThreadExecutionState(Native.EsContinuous);
        }
    }
}

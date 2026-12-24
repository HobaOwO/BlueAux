using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;
using System.Xml.Serialization;

namespace BlueAux
{
    // "BlueAux.exe --self-check <file>": tries the parts that work without a phone, writes what it found to the
    // file and returns 0 when all is well. build.cmd runs it after every build. It never touches the user's
    // settings, logs or network: settings stay in memory and CoPlay talks only inside this PC.
    static class SelfCheck
    {
        public static int Run(string file)
        {
            var lines = new List<string>();
            int failed = 0;
            Action<string, Action> check = (name, test) =>
            {
                try
                {
                    test();
                    lines.Add("ok      " + name);
                }
                catch (Exception ex)
                {
                    failed++;
                    lines.Add("FAILED  " + name + ": " + ex.GetBaseException().Message.Trim());
                }
            };

            check("window and themes load", Window);
            check("settings survive saving and loading", Settings);
            check("a damaged update is refused", Digest);
            check("a CoPlay guest hears nothing until it's allowed", CoPlayAllow);
            check("a CoPlay guest can be refused", CoPlayRefuse);
            File.WriteAllLines(file, lines);
            return failed;
        }

        static void Expect(bool ok, string what)
        {
            if (!ok) throw new Exception(what);
        }

        static void Window()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var settings = new AppSettings();
            Motion.Initialize(settings);
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Xaml.Load("Styles.xaml"));
            foreach (string theme in Theme.All)
            {
                settings.Theme = theme;
                Theme.Initialize(app, settings);
                var view = (FrameworkElement)Xaml.Load("MainView.xaml");
                view.Measure(new Size(400, 700));
                view.Arrange(new Rect(0, 0, 400, 700));
                Expect(view.ActualWidth > 0, "the window is empty in theme " + theme);
            }
        }

        static void Settings()
        {
            var serializer = new XmlSerializer(typeof(AppSettings));
            var before = new AppSettings { SkippedUpdate = "9.9.9", CoPlay = true };
            before.ForDevice("test").Nickname = "Test";
            using (var memory = new MemoryStream())
            {
                serializer.Serialize(memory, before);
                memory.Position = 0;
                var after = (AppSettings)serializer.Deserialize(memory);
                Expect(after.SkippedUpdate == "9.9.9" && after.CoPlay && after.Devices.Single().Nickname == "Test", "something was lost");
            }
        }

        static void Digest()
        {
            // SHA-256 of "abc", from the standard.
            const string Abc = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
            Expect(Updater.MatchesDigest(new byte[] { 97, 98, 99 }, Abc), "a good file was refused");
            Expect(!Updater.MatchesDigest(new byte[] { 97, 98 }, Abc), "a damaged file was accepted");
        }

        static void CoPlayAllow()
        {
            using (var host = new CoPlayHost("host", true, new IPEndPoint(IPAddress.Loopback, 0)))
            using (var guest = new CoPlayGuest(host.Address, "host"))
            {
                int songs = 0, pressed = 0;
                guest.Song += s => Interlocked.Increment(ref songs);
                host.Control += c => Interlocked.Increment(ref pressed);
                Action send = () =>
                {
                    host.SendAudio(0, new byte[960], 0, 240);
                    host.SendToGuests(new CoPlaySong { Title = "Test" }.Write());
                    guest.SendControl(0);
                    Thread.Sleep(200);
                };
                Wait(() => host.Asking.Length == 1 && guest.Waiting, "the host wasn't asked");
                send();
                Expect(guest.AudioPackets == 0 && songs == 0 && pressed == 0 && host.GuestNames.Length == 0, "it got in without a yes");
                host.Answer(host.Asking[0].Value, true);
                send();
                Expect(guest.AudioPackets == 1 && songs == 1 && pressed == 1 && host.GuestNames.Length == 1, "it was allowed but got nothing");
                Expect(!guest.Waiting && host.Asking.Length == 0, "it still waits after the yes");
            }
        }

        static void CoPlayRefuse()
        {
            using (var host = new CoPlayHost("host", true, new IPEndPoint(IPAddress.Loopback, 0)))
            using (var guest = new CoPlayGuest(host.Address, "host"))
            {
                var told = new ManualResetEvent(false);
                guest.HostLeft += () => told.Set();
                Wait(() => host.Asking.Length == 1, "the host wasn't asked");
                host.Answer(host.Asking[0].Value, false);
                Expect(told.WaitOne(2000), "the guest wasn't told");
                Thread.Sleep(700);
                Expect(host.Asking.Length == 0 && host.GuestNames.Length == 0, "it asks again by itself");
            }
        }

        static void Wait(Func<bool> until, string otherwise)
        {
            for (int i = 0; i < 60 && !until(); i++) Thread.Sleep(50);
            Expect(until(), otherwise);
        }
    }
}

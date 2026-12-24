using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace BlueAux
{
    // CoPlay: the PC the phone plays to (the host) sends its audio over the local network to other BlueAux PCs
    // (guests), and every PC plays it at the same moment. See docs/superpowers/specs/2026-11-18-coplay-design.md.

    // Time in 100 ns units of the performance counter: the clock WASAPI stamps captured audio with.
    static class HostClock
    {
        public const long Second = 10000000, Ms = 10000;
        static readonly long Freq = Stopwatch.Frequency;
        // Test only (--coplay-guest skew): pretend this PC's clock is 7 s off and runs 0.02 % fast, like
        // another PC's would, to exercise the clock sync and the drift correction on one PC.
        public static bool Skewed;

        public static long Now
        {
            get
            {
                long qpc = Stopwatch.GetTimestamp();
                long now = qpc / Freq * Second + qpc % Freq * Second / Freq;
                return Skewed ? now + 7 * Second + now / 5000 : now;
            }
        }
    }

    // coplay.log: what CoPlay saw, a line every couple of seconds while it runs. No phone or song names.
    static class CoPlayLog
    {
        static readonly object Sync = new object();
        static DiagLog log;

        public static void Init(string fileName)
        {
            try { Directory.CreateDirectory(AppSettings.Folder); }
            catch { }
            log = new DiagLog(Path.Combine(AppSettings.Folder, fileName), 2000000);
        }

        public static void Write(string format, params object[] args)
        {
            if (log == null) return;
            string line = DateTime.Now.ToString("HH:mm:ss.fff ") + (args.Length > 0 ? string.Format(format, args) : format);
            lock (Sync) log.Write(line);
        }
    }

    // What the host's phone is playing, sent to guests every second: they show it on their own card.
    public sealed class CoPlaySong
    {
        public string Title, Artist;
        public bool Playing, AllowControl;
        // Seconds into the song and its length; Length 0 when unknown.
        public double At, Length;
        // When a guest got it, to count the position on.
        public DateTime Received;

        // Where the song is now on this PC, which plays it CoPlayPlayer.Delay behind the host.
        public double AtNow
        {
            get
            {
                if (!Playing) return At;
                double behind = (double)CoPlayPlayer.Delay / HostClock.Second;
                return Math.Max(0, Math.Min(Length, At + (DateTime.UtcNow - Received).TotalSeconds - behind));
            }
        }

        // Body: flags (1 playing, 2 control allowed), at and length in ms (4 bytes each), then title and
        // artist, each a 1-byte length and up to 200 bytes of UTF-8. No title: nothing is playing.
        public byte[] Write()
        {
            byte[] title = Text(Title), artist = Text(Artist);
            var p = CoPlayWire.Packet(CoPlayWire.Song, 9 + 2 + title.Length + artist.Length);
            p[4] = (byte)((Playing ? 1 : 0) | (AllowControl ? 2 : 0));
            Buffer.BlockCopy(BitConverter.GetBytes((int)(At * 1000)), 0, p, 5, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((int)(Length * 1000)), 0, p, 9, 4);
            p[13] = (byte)title.Length;
            Buffer.BlockCopy(title, 0, p, 14, title.Length);
            p[14 + title.Length] = (byte)artist.Length;
            Buffer.BlockCopy(artist, 0, p, 15 + title.Length, artist.Length);
            return p;
        }

        // Null when the packet is malformed.
        public static CoPlaySong Read(byte[] p)
        {
            if (p.Length < 15) return null;
            int titleLength = p[13];
            if (p.Length < 15 + titleLength) return null;
            int artistLength = p[14 + titleLength];
            if (p.Length < 15 + titleLength + artistLength) return null;
            return new CoPlaySong
            {
                Playing = (p[4] & 1) != 0,
                AllowControl = (p[4] & 2) != 0,
                At = Math.Max(0, BitConverter.ToInt32(p, 5) / 1000.0),
                Length = Math.Max(0, BitConverter.ToInt32(p, 9) / 1000.0),
                Title = Encoding.UTF8.GetString(p, 14, titleLength),
                Artist = Encoding.UTF8.GetString(p, 15 + titleLength, artistLength),
                Received = DateTime.UtcNow,
            };
        }

        // shortcut: cuts at 200 bytes, which can split a UTF-8 character at the end; titles are rarely that long.
        static byte[] Text(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            if (b.Length > 200) Array.Resize(ref b, 200);
            return b;
        }
    }

    // Every packet starts "BX", the version and its type. Anything else on the port is ignored.
    static class CoPlayWire
    {
        public const int Port = 47101;
        public const byte Audio = 1, Ping = 2, Pong = 3, Discover = 4, HostHere = 5, Bye = 6;
        // Song: host to guests, what's playing (CoPlaySong). Control: guest to host, a button (PhoneMedia's
        // PlayCommand...PreviousCommand).
        public const byte Song = 7, Control = 8;
        // Host to a guest that still needs a yes there. Versions before 1.7.5 ignore it and say "waiting for music".
        public const byte Waiting = 9;
        // The audio on the wire: 48 kHz, 16-bit stereo. 240 frames (5 ms, 960 bytes) per packet fits one
        // Wi-Fi frame without splitting.
        public const int Rate = 48000, FrameBytes = 4, MaxFrames = 240, AudioHeader = 12;
        const byte Version = 1;

        public static byte[] Packet(byte type, int bodyLength)
        {
            var p = new byte[4 + bodyLength];
            p[0] = (byte)'B';
            p[1] = (byte)'X';
            p[2] = Version;
            p[3] = type;
            return p;
        }

        public static int TypeOf(byte[] p)
        {
            return p != null && p.Length >= 4 && p[0] == 'B' && p[1] == 'X' && p[2] == Version ? p[3] : 0;
        }

        public static byte[] WithName(byte type, int before, string name)
        {
            byte[] text = Encoding.UTF8.GetBytes(name ?? "");
            if (text.Length > 64) Array.Resize(ref text, 64);
            var p = Packet(type, before + text.Length);
            Buffer.BlockCopy(text, 0, p, 4 + before, text.Length);
            return p;
        }

        public static string NameIn(byte[] p, int at)
        {
            if (p.Length <= at) return "";
            return Encoding.UTF8.GetString(p, at, Math.Min(64, p.Length - at));
        }

        public static void Put(byte[] p, int at, long value)
        {
            for (int i = 0; i < 8; i++) p[at + i] = (byte)(value >> (8 * i));
        }

        // Windows reports an ICMP "port unreachable" from an earlier send as an error on the next Receive;
        // that only means a guest or host went away, so turn it off (SIO_UDP_CONNRESET).
        public static UdpClient Open(int port)
        {
            return Open(new IPEndPoint(IPAddress.Any, port));
        }

        public static UdpClient Open(IPEndPoint listen)
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.IOControl(-1744830452, new byte[] { 0 }, null);
            udp.Client.Bind(listen);
            return udp;
        }
    }

    // The host: answers "who's hosting", asks its user about every PC that pings it, and sends the audio to the
    // ones allowed. A yes holds for that PC's address until hosting stops.
    sealed class CoPlayHost : IDisposable
    {
        sealed class Guest
        {
            public string Name;
            public long LastSeen;
            public bool Allowed, Refused;
        }

        // More at once than anyone would answer: something is flooding the port.
        const int MaxAsking = 8;

        static readonly long GuestTimeout = 5 * HostClock.Second;
        readonly UdpClient udp;
        readonly byte[] hereReply;
        readonly Dictionary<IPEndPoint, Guest> guests = new Dictionary<IPEndPoint, Guest>();
        readonly Timer expiry;
        readonly bool ask;
        readonly HashSet<IPAddress> allowed = new HashSet<IPAddress>();
        volatile bool stopped;
        long sent;

        // Raised on a background thread when a guest joins or leaves.
        public event Action GuestsChanged;
        // A PC wants to play along: its name (background thread).
        public event Action<string> Asked;
        // A guest pressed a playback button (background thread).
        public event Action<byte> Control;

        // Throws SocketException when the port is taken (another host on this PC).
        // ask: false lets everyone in (the test host). listen: only for the self-check, which stays inside this PC.
        public CoPlayHost(string name, bool ask, IPEndPoint listen = null)
        {
            this.ask = ask;
            udp = CoPlayWire.Open(listen ?? new IPEndPoint(IPAddress.Any, CoPlayWire.Port));
            hereReply = CoPlayWire.WithName(CoPlayWire.HostHere, 0, name);
            new Thread(Receive) { IsBackground = true, Name = "CoPlay host" }.Start();
            expiry = new Timer(_ => Expire(), null, 1000, 1000);
            CoPlayLog.Write("host: listening on UDP port {0}", CoPlayWire.Port);
        }

        public string[] GuestNames
        {
            get
            {
                lock (guests) return guests.Values.Where(g => g.Allowed).Select(g => g.Name).OrderBy(n => n).ToArray();
            }
        }

        public IPEndPoint Address { get { return (IPEndPoint)udp.Client.LocalEndPoint; } }

        // Who's waiting for a yes: name and address.
        public KeyValuePair<string, IPEndPoint>[] Asking
        {
            get
            {
                lock (guests)
                    return guests.Where(g => !g.Value.Allowed && !g.Value.Refused).OrderBy(g => g.Value.Name)
                        .Select(g => new KeyValuePair<string, IPEndPoint>(g.Value.Name, g.Key)).ToArray();
            }
        }

        public void Answer(IPEndPoint asking, bool allow)
        {
            lock (guests)
            {
                Guest guest;
                if (!guests.TryGetValue(asking, out guest)) return;
                guest.Allowed = allow;
                guest.Refused = !allow;
                if (allow) allowed.Add(asking.Address);
            }
            // A no makes the guest stop; pressing Join there asks again.
            if (!allow) Send(CoPlayWire.Packet(CoPlayWire.Bye, 0), asking);
            CoPlayLog.Write("host: {0} {1}", asking, allow ? "allowed" : "refused");
            Raise();
        }

        IPEndPoint[] AllowedGuests()
        {
            lock (guests) return guests.Where(g => g.Value.Allowed).Select(g => g.Key).ToArray();
        }

        public long PacketsSent { get { return Interlocked.Read(ref sent); } }

        void Receive()
        {
            while (!stopped)
            {
                IPEndPoint from = null;
                byte[] p;
                try
                {
                    p = udp.Receive(ref from);
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException)
                {
                    if (stopped) return;
                    continue;
                }

                switch (CoPlayWire.TypeOf(p))
                {
                    case CoPlayWire.Discover:
                        Send(hereReply, from);
                        break;
                    case CoPlayWire.Ping:
                        if (p.Length < 12) break;
                        var pong = CoPlayWire.Packet(CoPlayWire.Pong, 16);
                        Buffer.BlockCopy(p, 4, pong, 4, 8);
                        CoPlayWire.Put(pong, 12, HostClock.Now);
                        Send(pong, from);
                        Seen(from, CoPlayWire.NameIn(p, 12));
                        break;
                    case CoPlayWire.Control:
                        bool known;
                        lock (guests) known = guests.ContainsKey(from) && guests[from].Allowed;
                        var control = Control;
                        if (known && p.Length >= 5 && control != null) control(p[4]);
                        break;
                    case CoPlayWire.Bye:
                        bool left;
                        lock (guests) left = guests.Remove(from);
                        if (left)
                        {
                            CoPlayLog.Write("host: {0} left", from);
                            Raise();
                        }
                        break;
                }
            }
        }

        void Seen(IPEndPoint from, string name)
        {
            bool joined = false, waiting;
            lock (guests)
            {
                Guest guest;
                if (!guests.TryGetValue(from, out guest))
                {
                    bool welcome = !ask || allowed.Contains(from.Address);
                    if (!welcome && guests.Values.Count(g => !g.Allowed) >= MaxAsking) return;
                    guest = new Guest { Allowed = welcome };
                    guests[from] = guest;
                    joined = true;
                }
                guest.Name = name.Length > 0 ? name : from.Address.ToString();
                guest.LastSeen = HostClock.Now;
                waiting = !guest.Allowed && !guest.Refused;
                name = guest.Name;
            }
            if (waiting) Send(CoPlayWire.Packet(CoPlayWire.Waiting, 0), from);
            if (joined)
            {
                CoPlayLog.Write("host: {0} {1} from {2}", name, waiting ? "asks to join" : "joined", from);
                Raise();
                var asked = Asked;
                if (waiting && asked != null) asked(name);
            }
        }

        void Expire()
        {
            long now = HostClock.Now;
            List<IPEndPoint> gone;
            lock (guests)
            {
                gone = guests.Where(g => now - g.Value.LastSeen > GuestTimeout).Select(g => g.Key).ToList();
                foreach (var key in gone) guests.Remove(key);
            }
            foreach (var key in gone) CoPlayLog.Write("host: {0} stopped answering, dropped", key);
            if (gone.Count > 0) Raise();
        }

        // Sends audio stamped with the host time of its first frame to every guest, in packets of up to 5 ms.
        public void SendAudio(long time, byte[] pcm, int offset, int frames)
        {
            IPEndPoint[] targets = AllowedGuests();
            if (targets.Length == 0) return;
            for (int done = 0; done < frames; done += CoPlayWire.MaxFrames)
            {
                int n = Math.Min(CoPlayWire.MaxFrames, frames - done);
                var p = CoPlayWire.Packet(CoPlayWire.Audio, 8 + n * CoPlayWire.FrameBytes);
                CoPlayWire.Put(p, 4, time + done * HostClock.Second / CoPlayWire.Rate);
                Buffer.BlockCopy(pcm, offset + done * CoPlayWire.FrameBytes, p, CoPlayWire.AudioHeader, n * CoPlayWire.FrameBytes);
                foreach (var target in targets) Send(p, target);
            }
        }

        public void SendToGuests(byte[] p)
        {
            foreach (var target in AllowedGuests()) Send(p, target);
        }

        void Send(byte[] p, IPEndPoint to)
        {
            try
            {
                udp.Send(p, p.Length, to);
                Interlocked.Increment(ref sent);
            }
            catch { }
        }

        void Raise()
        {
            var handler = GuestsChanged;
            if (handler != null) handler();
        }

        public void Dispose()
        {
            if (stopped) return;
            stopped = true;
            expiry.Dispose();
            var bye = CoPlayWire.Packet(CoPlayWire.Bye, 0);
            IPEndPoint[] targets;
            lock (guests) targets = guests.Keys.ToArray();
            foreach (var target in targets) Send(bye, target);
            udp.Close();
            CoPlayLog.Write("host: stopped");
        }
    }

    // A guest: pings its host twice a second (that's also how the host knows it's there) and works out
    // the difference between the host's clock and its own from the answers.
    sealed class CoPlayGuest : IDisposable
    {
        public readonly IPEndPoint Host;
        public readonly string HostName;
        readonly UdpClient udp;
        readonly byte[] ping;
        readonly Timer pinger;
        // The last 8 answers (4 s): the one with the shortest round trip was delayed least by the network.
        // Not longer: clocks drift apart, so an old answer goes stale.
        readonly long[] trips = new long[8], offsets = new long[8];
        int answers;
        long offset, trip, lastPong, lastAudio, lastWaiting, audioPackets;
        volatile bool stopped;

        // hostTime of the first frame, the packet, where the PCM starts in it, how many frames.
        public event Action<long, byte[], int, int> Audio;
        // The host stopped hosting.
        public event Action HostLeft;
        // What the host's phone is playing (background thread).
        public event Action<CoPlaySong> Song;

        public CoPlayGuest(IPEndPoint host, string hostName)
        {
            Host = host;
            HostName = hostName;
            udp = CoPlayWire.Open(0);
            // Counts as answering for the first 4 s, so a guest that just joined doesn't say "no answer".
            lastPong = HostClock.Now;
            lastWaiting = long.MinValue / 2;
            ping = CoPlayWire.WithName(CoPlayWire.Ping, 8, Environment.MachineName);
            new Thread(Receive) { IsBackground = true, Name = "CoPlay guest" }.Start();
            pinger = new Timer(_ => Ping(), null, 0, 500);
            CoPlayLog.Write("guest: joining {0} at {1}", hostName, host);
        }

        // Host time minus this PC's time, in 100 ns.
        public long Offset { get { return Interlocked.Read(ref offset); } }
        public long RoundTrip { get { return Interlocked.Read(ref trip); } }
        public long AudioPackets { get { return Interlocked.Read(ref audioPackets); } }
        // The host answered in the last 4 s.
        public bool Answering { get { return HostClock.Now - Interlocked.Read(ref lastPong) < 4 * HostClock.Second; } }
        public bool Receiving { get { return HostClock.Now - Interlocked.Read(ref lastAudio) < 2 * HostClock.Second; } }

        // The host still has to say yes (it repeats that with every ping, twice a second).
        public bool Waiting { get { return HostClock.Now - Interlocked.Read(ref lastWaiting) < 2 * HostClock.Second; } }

        public long ToHost(long local) { return local + Offset; }

        public void SendControl(byte command)
        {
            var p = CoPlayWire.Packet(CoPlayWire.Control, 1);
            p[4] = command;
            try { udp.Send(p, p.Length, Host); }
            catch { }
        }

        void Ping()
        {
            if (stopped) return;
            CoPlayWire.Put(ping, 4, HostClock.Now);
            try { udp.Send(ping, ping.Length, Host); }
            catch { }
        }

        void Receive()
        {
            while (!stopped)
            {
                IPEndPoint from = null;
                byte[] p;
                try
                {
                    p = udp.Receive(ref from);
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException)
                {
                    if (stopped) return;
                    continue;
                }
                if (!from.Equals(Host)) continue;

                switch (CoPlayWire.TypeOf(p))
                {
                    case CoPlayWire.Pong:
                        if (p.Length < 20) break;
                        long t3 = HostClock.Now, t1 = BitConverter.ToInt64(p, 4), t2 = BitConverter.ToInt64(p, 12);
                        Clock(t1, t2, t3);
                        break;
                    case CoPlayWire.Waiting:
                        Interlocked.Exchange(ref lastWaiting, HostClock.Now);
                        break;
                    case CoPlayWire.Audio:
                        int bytes = p.Length - CoPlayWire.AudioHeader;
                        if (bytes <= 0 || bytes % CoPlayWire.FrameBytes != 0) break;
                        Interlocked.Exchange(ref lastAudio, HostClock.Now);
                        Interlocked.Exchange(ref lastWaiting, long.MinValue / 2);
                        Interlocked.Increment(ref audioPackets);
                        var handler = Audio;
                        if (handler != null) handler(BitConverter.ToInt64(p, 4), p, CoPlayWire.AudioHeader, bytes / CoPlayWire.FrameBytes);
                        break;
                    case CoPlayWire.Song:
                        var song = CoPlaySong.Read(p);
                        var told = Song;
                        if (song != null && told != null) told(song);
                        break;
                    case CoPlayWire.Bye:
                        CoPlayLog.Write("guest: the host stopped");
                        var left = HostLeft;
                        if (left != null) left();
                        break;
                }
            }
        }

        // NTP-style: the host stamped t2 halfway (we assume) between our t1 and t3.
        void Clock(long t1, long t2, long t3)
        {
            long rtt = t3 - t1;
            if (rtt < 0 || rtt > HostClock.Second) return;
            lock (trips)
            {
                int i = answers++ % trips.Length;
                trips[i] = rtt;
                offsets[i] = t2 - (t1 + t3) / 2;
                int n = Math.Min(answers, trips.Length), best = 0;
                for (int k = 1; k < n; k++) if (trips[k] < trips[best]) best = k;
                Interlocked.Exchange(ref offset, offsets[best]);
                Interlocked.Exchange(ref trip, trips[best]);
            }
            Interlocked.Exchange(ref lastPong, t3);
        }

        // Asks the network who's hosting and waits for answers: host PC name and address, one per name.
        public static List<KeyValuePair<string, IPEndPoint>> Find(int waitMs)
        {
            var found = new List<KeyValuePair<string, IPEndPoint>>();
            using (var udp = CoPlayWire.Open(0))
            {
                udp.EnableBroadcast = true;
                var ask = CoPlayWire.Packet(CoPlayWire.Discover, 0);
                foreach (var target in BroadcastTargets())
                {
                    try { udp.Send(ask, ask.Length, new IPEndPoint(target, CoPlayWire.Port)); }
                    catch { }
                }
                var until = DateTime.UtcNow.AddMilliseconds(waitMs);
                while (true)
                {
                    int left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) break;
                    udp.Client.ReceiveTimeout = left;
                    IPEndPoint from = null;
                    byte[] p;
                    try { p = udp.Receive(ref from); }
                    catch (SocketException) { break; }
                    if (CoPlayWire.TypeOf(p) != CoPlayWire.HostHere) continue;
                    string name = CoPlayWire.NameIn(p, 4);
                    if (found.Any(f => f.Key == name)) continue;
                    found.Add(new KeyValuePair<string, IPEndPoint>(name, from));
                }
            }
            return found;
        }

        // 255.255.255.255 only leaves through one network card, so also each card's own broadcast address;
        // and this PC itself, for a host on the same PC.
        static IEnumerable<IPAddress> BroadcastTargets()
        {
            var targets = new List<IPAddress> { IPAddress.Broadcast, IPAddress.Loopback };
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null) continue;
                        byte[] a = unicast.Address.GetAddressBytes(), m = unicast.IPv4Mask.GetAddressBytes();
                        for (int i = 0; i < 4; i++) a[i] = (byte)(a[i] | ~m[i]);
                        targets.Add(new IPAddress(a));
                    }
                }
            }
            catch { }
            return targets.Distinct();
        }

        public void Dispose()
        {
            if (stopped) return;
            stopped = true;
            pinger.Dispose();
            try
            {
                var bye = CoPlayWire.Packet(CoPlayWire.Bye, 0);
                udp.Send(bye, bye.Length, Host);
            }
            catch { }
            udp.Close();
            CoPlayLog.Write("guest: left");
        }
    }

    // Hidden test switches, so a host and a guest can run on one PC next to the normal app:
    //   BlueAux.exe --coplay-host [phone] [loud]  a host with no window (logs to coplay-host.log), sending a test
    //                                             beep every second, or the phone's audio
    //   BlueAux.exe --coplay-guest [ip] [loud]    a guest with no window (coplay-guest.log); joins the first host
    // Their players send silence to the speakers unless "loud" is given; the logs show what they play.
    static class CoPlayDebug
    {
        static bool loud;

        public static int Run(string[] args)
        {
            loud = args.Contains("loud");
            HostClock.Skewed = args[0] == "--coplay-guest" && args.Contains("skew");
            if (args[0] == "--coplay-host")
            {
                CoPlayLog.Init("coplay-host.log");
                bool phone = args.Contains("phone");
                CoPlayLog.Write("--- debug host started, sending {0}", phone ? "the phone's audio" : "a test beep every second");
                using (var host = new CoPlayHost(Environment.MachineName + " (test)", args.Contains("ask")))
                using (var player = new CoPlayPlayer(t => t, !loud))
                {
                    AudioSink send = (time, pcm, offset, frames) =>
                    {
                        host.SendAudio(time, pcm, offset, frames);
                        player.Add(time, pcm, offset, frames);
                    };
                    var capture = phone ? new PhoneCapture(send) : null;
                    var tone = phone ? null : new ToneSource(send, args.Contains("wobble") ? 1 : args.Contains("wobble-raw") ? 2 : 0);
                    // A made-up song for the guests' cards; `control` lets them press its buttons, which pause it.
                    var song = new CoPlaySong { Title = "Test song", Artist = "BlueAux", Playing = true, Length = 200, AllowControl = args.Contains("control") };
                    var started = DateTime.UtcNow;
                    host.Control += command =>
                    {
                        CoPlayLog.Write("host: a guest pressed button {0}", command);
                        song.Playing = command == 0 || (command == 2 && !song.Playing);
                    };
                    for (int second = 0; ; second++)
                    {
                        Thread.Sleep(1000);
                        song.At = (DateTime.UtcNow - started).TotalSeconds % 200;
                        host.SendToGuests(song.Write());
                        if (second % 2 == 0) continue;
                        // With no window there's no phone watcher: take whichever phone stream Windows has active.
                        if (capture != null) capture.InputId = SoundCheck.InputIdOf(SoundCheck.Read(Guid.Empty, null).StreamId);
                        CoPlayLog.Write("host: {0} guest(s) [{1}], {2} packets sent{3}", host.GuestNames.Length, string.Join(", ", host.GuestNames),
                            host.PacketsSent, capture != null ? ", phone input " + (capture.InputId ?? "not found") : "");
                    }
                }
            }
            if (args[0] == "--coplay-guest") return RunGuest(args.Skip(1).FirstOrDefault(a => a != "loud" && a != "skew"));
            return 1;
        }

        static int RunGuest(string hostIp)
        {
            CoPlayLog.Init("coplay-guest.log");
            CoPlayLog.Write("--- debug guest started");
            while (true)
            {
                IPEndPoint host = null;
                string name = hostIp;
                if (hostIp != null) host = new IPEndPoint(IPAddress.Parse(hostIp), CoPlayWire.Port);
                else
                {
                    var found = CoPlayGuest.Find(1500);
                    CoPlayLog.Write("guest: found {0} host(s){1}", found.Count, found.Count > 0 ? ": " + string.Join(", ", found.Select(f => f.Key + " at " + f.Value)) : "");
                    if (found.Count == 0) continue;
                    host = found[0].Value;
                    name = found[0].Key;
                }

                var left = new ManualResetEvent(false);
                using (var guest = new CoPlayGuest(host, name))
                using (var player = new CoPlayPlayer(guest.ToHost, !loud))
                {
                    float peak = 0;
                    guest.Audio += (time, pcm, offset, frames) =>
                    {
                        peak = Math.Max(peak, Wasapi.Peak(pcm, offset, frames));
                        player.Add(time, pcm, offset, frames);
                    };
                    guest.HostLeft += () => left.Set();
                    while (!left.WaitOne(2000))
                    {
                        CoPlayLog.Write("guest: {0}, clock offset {1:0.000} ms, round trip {2:0.000} ms, {3} audio packets, peak {4:0.00}",
                            guest.Answering ? "host answering" : "NO ANSWER from host", guest.Offset / (double)HostClock.Ms,
                            guest.RoundTrip / (double)HostClock.Ms, guest.AudioPackets, peak);
                        peak = 0;
                    }
                }
                if (hostIp != null) return 0;
            }
        }
    }
}

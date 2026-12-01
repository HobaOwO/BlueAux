using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;

namespace BlueAux
{
    // Puts the iPhone's song in Windows' own media controls (the panel by the volume and in quick settings,
    // the lock screen, the keyboard's media keys), as if it played on the PC, and passes their buttons on to
    // the phone. A desktop app gets them for a window of its own: a hidden one, so they stay while the main
    // window is closed to the tray.
    // Windows calls ButtonPressed on another thread; Pressed is raised on the UI thread.
    sealed class SystemMedia
    {
        readonly System.Windows.Threading.Dispatcher dispatcher;
        readonly SystemMediaTransportControls controls;
        // Windows ties the controls to this window; it's never shown.
        System.Windows.Interop.HwndSource owner;
        string shownTitle, shownArtist, shownCover;
        bool shown;

        public SystemMedia(System.Windows.Threading.Dispatcher dispatcher)
        {
            this.dispatcher = dispatcher;
            try
            {
                owner = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("BlueAux media") { WindowStyle = 0 });
                var interop = (IInterop)WindowsRuntimeMarshal.GetActivationFactory(typeof(SystemMediaTransportControls));
                var iid = new Guid("99FA3FF4-1742-42A6-902E-087D41F965EC");   // ISystemMediaTransportControls
                controls = (SystemMediaTransportControls)interop.GetForWindow(owner.Handle, ref iid);
                controls.IsPlayEnabled = controls.IsPauseEnabled = controls.IsNextEnabled = controls.IsPreviousEnabled = true;
                controls.IsEnabled = false;
                controls.ButtonPressed += (s, e) =>
                {
                    var button = e.Button;
                    dispatcher.BeginInvoke(new Action(() => { var h = Pressed; if (h != null) h(button); }));
                };
            }
            catch (Exception ex)
            {
                // Older Windows: no media controls, everything else works.
                Log.Info("Windows media controls aren't available: " + ex.Message);
            }
        }

        public event Action<SystemMediaTransportControlsButton> Pressed;

        // ISystemMediaTransportControlsInterop (systemmediatransportcontrolsinterop.h).
        [ComImport, Guid("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
        interface IInterop
        {
            [return: MarshalAs(UnmanagedType.IInspectable)]
            object GetForWindow(IntPtr window, [In] ref Guid iid);
        }

        // A song to show (title null: none, and Windows' controls go away), whether it's playing, where it is
        // and how long it is (seconds; length 0 when unknown), and its cover file (or null).
        public void Update(string title, string artist, bool playing, double at, double length, string cover)
        {
            if (controls == null) return;
            try
            {
                if (title == null)
                {
                    if (!shown) return;
                    shown = false;
                    shownTitle = shownArtist = shownCover = null;
                    controls.PlaybackStatus = MediaPlaybackStatus.Closed;
                    controls.DisplayUpdater.ClearAll();
                    controls.DisplayUpdater.Update();
                    controls.IsEnabled = false;
                    return;
                }
                if (!shown)
                {
                    shown = true;
                    controls.IsEnabled = true;
                }
                controls.PlaybackStatus = playing ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
                if (title != shownTitle || artist != shownArtist || cover != shownCover)
                {
                    shownTitle = title;
                    shownArtist = artist;
                    shownCover = cover;
                    var display = controls.DisplayUpdater;
                    display.Type = MediaPlaybackType.Music;
                    display.MusicProperties.Title = title;
                    display.MusicProperties.Artist = artist ?? "";
                    display.Thumbnail = null;
                    display.Update();
                    if (cover != null) ShowCover(cover);
                }
                if (length > 0)
                {
                    controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
                    {
                        StartTime = TimeSpan.Zero,
                        MinSeekTime = TimeSpan.Zero,
                        Position = TimeSpan.FromSeconds(at),
                        MaxSeekTime = TimeSpan.FromSeconds(length),
                        EndTime = TimeSpan.FromSeconds(length)
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Info("Couldn't update Windows' media controls: " + ex.Message);
            }
        }

        async void ShowCover(string cover)
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(cover);
                if (cover != shownCover) return;
                controls.DisplayUpdater.Thumbnail = RandomAccessStreamReference.CreateFromFile(file);
                controls.DisplayUpdater.Update();
            }
            catch (Exception ex)
            {
                Log.Info("Couldn't show the cover in Windows' media controls: " + ex.Message);
            }
        }
    }
}

using System.Windows.Forms.Integration;
using System.Windows.Media;
using Easel.Visuals.Controls;
using Media = System.Windows.Controls.MediaElement;
using MediaState = System.Windows.Controls.MediaState;

namespace Demo.Services;

// 视频页共用一份 WPF 媒体宿主：每次新建 ElementHost 都会重建 HwndSource，
// 渲染后销毁会留下一个共享内存 Section，并重复支付 WPF 互操作初始化时间。
internal static class VideoMediaHost
{
    private static ElementHost? _host;
    private static Media? _media;
    private static NativeControlHost? _target;
    private static string? _source;
    private static bool _wantsPlayback = true;

    internal static Media? Media => _media;

    internal static bool IsStarted => _media?.Source is not null;

    internal static bool WantsPlayback => _wantsPlayback;

    // 空闲时把媒体栈和 HwndSource 都建好：首次换页不再付 WPF 互操作初始化时间。
    internal static void Prewarm()
    {
        Ensure();
        // 页面已经先挂上来了：宿主正在用，不能把它挪去预热门户。
        if (_target is not null || _host is not { IsHandleCreated: false } host)
        {
            return;
        }

        using var window = new PrewarmWindow
        {
            Bounds = new System.Drawing.Rectangle(-32000, -32000, 1, 1),
        };
        window.Controls.Add(host);
        host.Dock = System.Windows.Forms.DockStyle.Fill;
        window.Show();
        window.Controls.Remove(host);
        host.Visible = false;
    }

    private sealed class PrewarmWindow : System.Windows.Forms.Form
    {
        public PrewarmWindow()
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = System.Windows.Forms.FormStartPosition.Manual;
        }

        protected override bool ShowWithoutActivation => true;
    }

    // 旧页面的释放是延后的，新页面可能先挂上来；先把旧宿主摘掉，免得旧岛释放时顺手把它 Dispose。
    internal static void Attach(NativeControlHost target)
    {
        var media = Ensure();
        if (_target is { } previous && !ReferenceEquals(previous, target))
        {
            _host!.Visible = false;
            if (ReferenceEquals(previous.Child, _host))
            {
                previous.Child = null;
            }
        }

        _target = target;
        target.Child = _host;
        if (_wantsPlayback)
        {
            media.Play();
        }
        else
        {
            media.Pause();
        }
    }

    internal static void Detach(NativeControlHost target)
    {
        if (_host is null || !ReferenceEquals(_target, target))
        {
            return;
        }

        // 先藏再摘：控件离开父窗口后会成为顶层窗口，藏着的控件不会闪一下。
        _host.Visible = false;
        if (ReferenceEquals(target.Child, _host))
        {
            target.Child = null;
        }

        _target = null;
        _media?.Pause();
    }

    internal static void Start(string path)
    {
        var media = Ensure();
        if (!string.Equals(_source, path, StringComparison.Ordinal) || media.Source is null)
        {
            _source = path;
            media.Source = new Uri(path);
        }

        Play();
    }

    internal static void Play()
    {
        _wantsPlayback = true;
        _media?.Play();
    }

    internal static void Pause()
    {
        _wantsPlayback = false;
        _media?.Pause();
    }

    internal static void Shutdown()
    {
        _media?.Stop();
        _media?.Close();
        _media = null;
        _host?.Dispose();
        _host = null;
        _target = null;
        _source = null;
        _wantsPlayback = true;
    }

    private static Media Ensure()
    {
        if (_media is not null)
        {
            return _media;
        }

        _media = new Media
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            ScrubbingEnabled = true,
            Stretch = Stretch.Uniform,
            Volume = 0.75,
        };
        _host = new ElementHost { Child = _media };
        return _media;
    }
}

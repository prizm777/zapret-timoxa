using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Zapret2UI.Controls;

namespace Zapret2UI.Views;

/// <summary>
/// Which rasteriser draws this window: the GPU while the window is on screen with its animations,
/// the CPU otherwise.
///
/// <para><b>Why per window and not for the process.</b> App.OnStartup used to set
/// <c>RenderOptions.ProcessRenderMode = SoftwareOnly</c> for good — measured on the original UI without
/// the wave, that saved ~70 MB. With the full-window <see cref="DotWaveBackground"/> it turned into the
/// opposite: every wave frame made the CPU re-rasterise the whole window, effects and text included.
/// Measured (2026-12-13, 1280×720, i5-10400F): 49 % of a core with the wave, 0.3 % in lite mode.</para>
///
/// <para>So the process still starts in software (dialogs, toasts and a launch straight into the tray
/// never touch Direct3D), and this window alone switches its own render target
/// (<see cref="HwndTarget.RenderMode"/>) to the GPU while it is visible and not in lite mode or a paused
/// game mode. <c>ProcessRenderMode</c> is lifted at the same time — WPF forces software on every window
/// while it is set — and put back when the window goes software again, so a popup or toast opened later
/// follows the window. No GPU (tier 0, e.g. RDP) leaves everything in software and the wave throttled.</para>
/// </summary>
public partial class MainWindow
{
    private bool? _hardware;

    /// <summary>Decide the render mode again: on show/hide, minimise, lite mode and game-mode pause.</summary>
    private void UpdateRenderMode()
    {
        bool minimized = WindowState == WindowState.Minimized;
        // A minimised window is still IsVisible — without this the wave would keep computing frames
        // nobody sees.
        Wave.IsSuspended = minimized;

        // Tier last: it is only worth asking when the GPU is wanted at all.
        bool hardware = IsVisible && !_vm.IsLiteMode && !DotWaveBackground.IsPaused
                        && (RenderCapability.Tier >> 16) >= 1;
        DotWaveBackground.Throttled = !hardware;

        if (_hardware == hardware) return;
        if (PresentationSource.FromVisual(this) is not HwndSource { CompositionTarget: { } target })
            return;   // before SourceInitialized / after close: nothing to switch
        _hardware = hardware;

        if (hardware)
        {
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            target.RenderMode = RenderMode.Default;
        }
        else
        {
            target.RenderMode = RenderMode.SoftwareOnly;
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        SetContentCache(hardware);
    }

    /// <summary>
    /// While the wave runs on the GPU, everything above it is kept as a texture (<see cref="BitmapCache"/>):
    /// a wave frame then costs drawing the dots plus one textured quad per layer, instead of walking and
    /// re-drawing every panel, glyph run and drop shadow of the window on each frame. A layer whose content
    /// changes (hover, a tab switch, an animation) re-renders its texture by itself. Dropped in software
    /// mode: there it would only hold another window-sized bitmap in private memory.
    /// </summary>
    private void SetContentCache(bool on)
    {
        foreach (UIElement child in ContentRoot.Children)
        {
            if (ReferenceEquals(child, Wave)) continue;
            child.CacheMode = on ? new BitmapCache { SnapsToDevicePixels = true, EnableClearType = true } : null;
        }
    }

    /// <summary>The render target exists from SourceInitialized on. It is created under the process-wide
    /// software mode, so its preference is pinned to software explicitly — otherwise the later switch to
    /// <see cref="RenderMode.Default"/> would equal the stored preference and change nothing.</summary>
    private void InitRenderMode()
    {
        if (PresentationSource.FromVisual(this) is HwndSource { CompositionTarget: { } target })
            target.RenderMode = RenderMode.SoftwareOnly;
        _hardware = false;
        DotWaveBackground.PausedChanged += OnWavePausedChanged;
    }

    private void OnWavePausedChanged() => UpdateRenderMode();

    /// <summary>The static pause event would pin a closed window; taken back when the window goes.</summary>
    private void ReleaseRenderMode()
    {
        DotWaveBackground.PausedChanged -= OnWavePausedChanged;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        _hardware = null;
    }
}

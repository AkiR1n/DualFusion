using System;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
namespace DualFusion;

public partial class App
{
    bool switching;
    internal async Task SwitchTheme(bool value)
    {
        if (switching || value == dark) return;
        switching = true;
        try
        {
            if (Testing || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            {
                SetTheme(value); return;
            }
            if (companion != null) await companion.SnapshotTheme();
            if (quitting) return;
            var reveal = companion != null ? companion.RevealTheme() : Task.CompletedTask;
            SetTheme(value);
            await reveal;
        }
        catch (Exception e)
        {
            if (!quitting && value != dark) SetTheme(value);
            if (Testing) throw;
            Log.Write("切换动画：" + e.Message);
        }
        finally
        {
            companion?.EndReveal(); switching = false;
        }
    }
}

public sealed partial class Dashboard
{
    internal bool Revealing => OldTheme.Source != null;
    internal async Task SnapshotTheme()
    {
        if (!window.AppWindow.IsVisible || !Root.IsLoaded || Root.ActualWidth < 1) return;
        var image = new RenderTargetBitmap();
        await image.RenderAsync(Root);
        OldTheme.Source = image;
    }
    internal async Task RevealTheme()
    {
        if (!Revealing) return;
        if (!CompositionMotion.TryGetVisual(Root, out var visual)) return;
        var compositor = visual.Compositor;
        double cx = Root.ActualWidth * 0.5, cy = Root.ActualHeight * 0.5;
        var circle = compositor.CreateEllipseGeometry();
        circle.Center = new Vector2((float)cx, (float)cy);
        circle.Radius = new Vector2(1);
        visual.Clip = compositor.CreateGeometricClip(circle);
        var animation = compositor.CreateVector2KeyFrameAnimation();
        animation.InsertKeyFrame(0, new Vector2(1));
        animation.InsertKeyFrame(1, new Vector2((float)Math.Sqrt(cx * cx + cy * cy) + 4),
            compositor.CreateCubicBezierEasingFunction(new(.22f, .06f), new(.18f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(360);
        circle.StartAnimation("Radius", animation);
        await Task.Delay(390);
    }
    internal void EndReveal()
    {
        if (!Revealing) return;
        if (CompositionMotion.TryGetVisual(Root, out var visual))
        {
            try { visual.Clip = null; } catch { }
        }
        OldTheme.Source = null;
    }
}

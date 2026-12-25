using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace DualFusion;

// Guards WinUI 3 ElementCompositionPreview interop against mutual-exclusion conflicts with
// UIElement facade transitions (OpacityTransition / TranslationTransition / ScaleTransition /
// RotationTransition) and transient DWM/Composition COM failures so animation glitches never
// crash the process or interrupt the background controller engine.
internal static class CompositionMotion
{
    static readonly HashSet<string> LoggedFailures = new(StringComparer.Ordinal);

    internal static bool HasConflictingFacadeTransition(UIElement element) =>
        element.OpacityTransition != null ||
        element.TranslationTransition != null ||
        element.ScaleTransition != null ||
        element.RotationTransition != null;

    internal static bool TryGetVisual(UIElement? element, [NotNullWhen(true)] out Visual? visual)
    {
        visual = null;
        if (element == null || HasConflictingFacadeTransition(element))
            return false;
        try
        {
            visual = ElementCompositionPreview.GetElementVisual(element);
            return visual != null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or ObjectDisposedException or InvalidOperationException)
        {
            LogOnce("GetElementVisual", element, ex);
            return false;
        }
    }

    internal static bool TryEnableTranslation(UIElement? element, [NotNullWhen(true)] out Visual? visual)
    {
        visual = null;
        if (element == null || HasConflictingFacadeTransition(element))
            return false;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            visual = ElementCompositionPreview.GetElementVisual(element);
            return visual != null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or ObjectDisposedException or InvalidOperationException)
        {
            LogOnce("SetIsTranslationEnabled", element, ex);
            return false;
        }
    }

    internal static bool TrySetElementChildVisual(UIElement? element, Visual? childVisual)
    {
        if (element == null || HasConflictingFacadeTransition(element))
            return false;
        try
        {
            ElementCompositionPreview.SetElementChildVisual(element, childVisual);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or ObjectDisposedException or InvalidOperationException)
        {
            LogOnce("SetElementChildVisual", element, ex);
            return false;
        }
    }

    internal static void RunAnimationBatch(Compositor compositor, Action startAnimations, Action onCompleted)
    {
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        TypedEventHandler<object, CompositionBatchCompletedEventArgs>? handler = null;
        bool endAttempted = false;
        bool ended = false;
        bool completedFired = false;
        bool attached = false;
        try
        {
            startAnimations();
            handler = (_, _) =>
            {
                completedFired = true;
                try
                {
                    if (handler != null) batch.Completed -= handler;
                }
                catch { }
                try
                {
                    batch.Dispose();
                }
                catch { }
                onCompleted();
            };
            batch.Completed += handler;
            attached = true;
            endAttempted = true;
            batch.End();
            ended = true;
        }
        finally
        {
            if (!endAttempted)
            {
                try { batch.End(); } catch { }
            }
            if (!ended && !completedFired)
            {
                if (attached && handler != null)
                {
                    try { batch.Completed -= handler; } catch { }
                }
                try { batch.Dispose(); } catch { }
            }
        }
    }

    static void LogOnce(string op, UIElement element, Exception ex)
    {
        if (App.Testing) return;
        string key = $"{op}:{element.GetType().Name}:{ex.GetType().Name}:0x{ex.HResult:X8}";
        lock (LoggedFailures)
        {
            if (LoggedFailures.Count >= 32 || !LoggedFailures.Add(key)) return;
        }
        Log.Write($"Composition 动画已安全降级 ({op}/{element.GetType().Name}): {ex.GetType().Name} (0x{ex.HResult:X8}) {ex.Message}");
    }
}

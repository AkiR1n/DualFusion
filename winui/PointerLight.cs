using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace DualFusion;

// Windows 10 Fluent Reveal pointer-tracking highlight retired in favor of native Windows 11 Fluent 2
// control elevation & hover templates. Kept as harmless no-op stubs for source compatibility.
public sealed partial class Dashboard
{
    void ConnectLight() { }
    void ConfigureLight(bool enabled, bool dark) { }
    internal void HideLight() { }
    internal static bool LightSurface(DependencyObject item) => false;
    internal int ShowLight(Point p) => 0;
}

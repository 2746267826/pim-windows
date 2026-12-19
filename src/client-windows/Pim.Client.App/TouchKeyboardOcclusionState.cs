using System.Windows;

namespace Pim.Client.App;

internal sealed class TouchKeyboardOcclusionState
{
    private Rect? _testOverride;

    public Rect SystemSnapshot { get; private set; } = Rect.Empty;

    public Rect Current => _testOverride ?? SystemSnapshot;

    public void RefreshFromSystem(Rect occlusionRect)
        => SystemSnapshot = occlusionRect;

    public void SetTestOverride(Rect? occlusionRect)
        => _testOverride = occlusionRect;
}

using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace EveProxy;

// The main window's chromeless page host. A TabControl exposes its pages to UI Automation only through tab
// items placed in a tab strip, which this design does not have, so screen readers saw an empty tab control.
// Exposed as a plain pane, it presents the selected page's controls directly.
public sealed class PageHost : TabControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new PageHostAutomationPeer(this);

    private sealed class PageHostAutomationPeer(PageHost owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(PageHost);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }
}

using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;

namespace Capacitor.App.Views;

/// The keyboard and assistive-technology handle on the turn map: it takes focus, rings the capsule, and opens
/// the outline. It ignores the pointer, so clicks reach the map and never move focus.
internal sealed class ChatTurnOutlineToggle : Border {
    internal Action<bool>? ChangeOutline { get; set; }
    ExpandCollapseState _outlineState = ExpandCollapseState.Collapsed;

    public ChatTurnOutlineToggle() {
        Focusable = true;
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, "Turn outline");
        AutomationProperties.SetHelpText(this, $"Lists the loaded turns, to jump to one. {ShortcutLabels.TurnOutline} opens it from anywhere in the chat.");
    }

    internal bool IsOpen => _outlineState == ExpandCollapseState.Expanded;

    protected override AutomationPeer OnCreateAutomationPeer() => new TogglePeer(this);

    protected override void OnKeyDown(KeyEventArgs e) {
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Enter or Key.Space) {
            ChangeOutline?.Invoke(!IsOpen);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    internal void SetOutlineOpen(bool open) {
        var next = open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        var previous = _outlineState;
        if (next == previous) return;
        _outlineState = next;
        ControlAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, previous, next);
    }

    sealed class TogglePeer(ChatTurnOutlineToggle toggle) : ControlAutomationPeer(toggle), IExpandCollapseProvider {
        public ExpandCollapseState ExpandCollapseState => toggle._outlineState;
        public bool ShowsMenu => false;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;

        public void Expand() {
            EnsureEnabled();
            toggle.ChangeOutline?.Invoke(true);
        }

        public void Collapse() {
            EnsureEnabled();
            toggle.ChangeOutline?.Invoke(false);
        }
    }
}

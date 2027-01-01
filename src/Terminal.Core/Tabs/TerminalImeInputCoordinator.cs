namespace Terminal.Tabs;

internal enum ImeCommitAction
{
    None,
    UpdateOverlay,
    ScheduleCommittedFlush
}

internal sealed class TerminalImeInputCoordinator
{
    public bool ImeCompositionActive { get; private set; }
    public bool HasPendingProxyText { get; private set; }
    public bool IsResettingProxyText { get; private set; }
    public bool DeferredFlushQueued { get; private set; }

    public bool ShouldUseProxyCaret =>
        HasPendingProxyText && ImeCompositionActive;

    private string _committedText = string.Empty;

    public void BeginOrUpdateComposition() => ImeCompositionActive = true;

    public bool OnProxyTextChanged(bool hasPendingText)
    {
        HasPendingProxyText = hasPendingText;
        return !IsResettingProxyText;
    }

    /// <summary>確定したがまだシェルへ送っていない文字列を取り出す。</summary>
    public string TakeCommittedText()
    {
        string text = _committedText;
        _committedText = string.Empty;
        return text;
    }

    public ImeCommitAction Commit(bool hasPendingText, string committedText = "")
    {
        HasPendingProxyText = hasPendingText;
        if (IsResettingProxyText)
        {
            return ImeCommitAction.None;
        }

        ImeCompositionActive = false;
        DeferredFlushQueued = false;
        _committedText = hasPendingText ? _committedText + committedText : string.Empty;
        return hasPendingText
            ? ImeCommitAction.ScheduleCommittedFlush
            : ImeCommitAction.UpdateOverlay;
    }

    public bool CanFlushProxyText() => !IsResettingProxyText && HasPendingProxyText;

    public bool TryQueueDeferredFlush()
    {
        if (DeferredFlushQueued)
        {
            return false;
        }

        DeferredFlushQueued = true;
        return true;
    }

    public bool TryConsumeDeferredFlush()
    {
        if (!DeferredFlushQueued)
        {
            return false;
        }

        DeferredFlushQueued = false;
        return true;
    }

    public void BeginReset()
    {
        ImeCompositionActive = false;
        DeferredFlushQueued = false;
        HasPendingProxyText = false;
        _committedText = string.Empty;
        IsResettingProxyText = true;
    }

    public void EndReset() => IsResettingProxyText = false;
}

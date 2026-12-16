namespace Monitor.App.Infrastructure.System;

internal enum UuPopupState { Unknown, Active, Ended }
internal readonly record struct UuPopupSample(UuPopupState State, string? Suffix, long ObservedTicks)
{
    internal string? SizeText { get; init; }
}

// No live desktop access from the session, compute or replay tests.
internal sealed class UuControlPopup : IDisposable
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(7);
    internal UuPopupSample Current { get; set; }
    internal UuPopupSample Observe(int sessionId, long nowTicks) => Current;
    internal void Clear() => Current = default;
    public void Dispose() => Clear();
}

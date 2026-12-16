namespace Monitor.App.Infrastructure.System;

public sealed record UuControllerUiInfo(string DisplayName, int Count, string? Duration);
public static class UuControllerUi
{
    public static UuControllerUiInfo? TryRead() => null;
}

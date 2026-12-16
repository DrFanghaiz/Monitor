namespace Monitor.App.Models;

public sealed record HistoryPage<T>(List<T> Items, int TotalCount, int PageIndex);

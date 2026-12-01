using System.Text.Json;
using RimWise.Integration.Steam;

internal static class UnsubscribeProtocolChecks
{
    internal static void Run(Action<string, Action> check)
    {
        check("Batch unsubscribe results preserve per-item outcomes", () =>
        {
            var line = JsonSerializer.Serialize(new { Success = true, Operation = "unsubscribe-many", Items = new[]
            {
                new { Id = "123", Success = true, Error = (string?)null },
                new { Id = "456", Success = false, Error = (string?)"Steam 未确认" }
            } });
            var result = SteamWorkshopClient.ParseUnsubscribeResult(line, ["123", "456"], 0);
            if (result.Count != 2 || !result[0].Success || result[1].Success || result[1].Error != "Steam 未确认")
                throw new Exception("Per-item result was changed");
        });
        check("Batch unsubscribe rejects missing or unrelated results", () =>
        {
            var line = JsonSerializer.Serialize(new { Success = true, Operation = "unsubscribe-many", Items = new[]
            { new { Id = "789", Success = true, Error = (string?)null } } });
            try { SteamWorkshopClient.ParseUnsubscribeResult(line, ["123"], 0); }
            catch (IOException) { return; }
            throw new Exception("Unrelated result accepted");
        });
        check("Batch unsubscribe rejects contradictory success/error data", () =>
        {
            var line = JsonSerializer.Serialize(new { Success = true, Operation = "unsubscribe-many", Items = new[]
            { new { Id = "123", Success = true, Error = (string?)"not successful" } } });
            try { SteamWorkshopClient.ParseUnsubscribeResult(line, ["123"], 0); }
            catch (IOException) { return; }
            throw new Exception("Contradictory result accepted");
        });
        check("One unsubscribe response preserves all results beyond the former 32-item batches", () =>
        {
            var ids = Enumerable.Range(0, 96).Select(index => (50_000_000_000UL + (uint)index).ToString()).ToArray();
            var items = ids.Select(id => new { Id = id, Success = true, Error = (string?)null }).ToArray();
            var line = JsonSerializer.Serialize(new { Success = true, Operation = "unsubscribe-many", Items = items });
            var result = SteamWorkshopClient.ParseUnsubscribeResult(line, ids, 0);
            if (result.Count != ids.Length || !result.Select(item => item.Id).ToHashSet(StringComparer.Ordinal).SetEquals(ids)
                || result.Any(item => !item.Success))
                throw new Exception("Large single-operation result set was not preserved");
        });
    }
}

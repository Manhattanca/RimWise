using System.Text.Json;
using RimWise.Integration.Steam;

if (File.Exists(Path.Combine(AppContext.BaseDirectory, "helper-session-fixture.txt"))
    && args.FirstOrDefault(a => a.StartsWith("-savedatafolder=", StringComparison.Ordinal)) is { } helperData)
{
    Environment.ExitCode = await TestHelperSessionChecks.Child(helperData["-savedatafolder=".Length..]);
    return;
}

if (args.Length == 2 && args[0] == "--fast-update-live-probe")
{
    await FastUpdateChecks.ProbeLiveAsync(args[1]);
    return;
}

if (args.Length == 1 && args[0] == "--unsubscribe-protocol-checks")
{
    var passed = new List<string>(); var failures = new List<string>();
    UnsubscribeProtocolChecks.Run((name, test) =>
    {
        try { test(); passed.Add(name); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex.Message); }
    });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = passed.Count, Failed = failures.Count, Checks = passed, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 1 && args[0] == "--steam-activity-checks")
{
    var passed = new List<string>(); var failures = new List<string>();
    SteamActivityChecks.Run((name, test) =>
    {
        try { test(); passed.Add(name); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex); }
    });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = passed.Count, Failed = failures.Count, Checks = passed, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 1 && args[0] == "--steam-activity-probe")
{
    Console.WriteLine(JsonSerializer.Serialize(new SteamActivityMonitor().Inspect()));
    return;
}

if (args.Length >= 1 && args[0] == "--suspected-mod-failure-checks")
{
    var passed = new List<string>(); var failures = new List<string>();
    SuspectedModFailureChecks.Run((name, test) =>
    {
        try { test(); passed.Add(name); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex); }
    });
    if (args.Length == 3) SuspectedModFailureChecks.Replay(args[1], args[2]);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = passed.Count, Failed = failures.Count, Checks = passed, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 1 && args[0] == "--fast-update-checks")
{
    var passed = new List<string>(); var failures = new List<string>();
    void Record(string name, Action test)
    {
        try { test(); passed.Add(name); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex); }
    }
    ReleaseUpdateChecks.Run(Record);
    ReleaseNotesChecks.Run(Record);
    FastUpdateChecks.Run(Record);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = passed.Count, Failed = failures.Count, Checks = passed, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 2 && args[0] == "--ordering-cycle-checks")
{
    Directory.CreateDirectory(args[1]);
    var results = new List<string>(); var failures = new List<string>();
    void Record(string name, Action test)
    {
        try { test(); results.Add(name); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex); }
    }
    SorterChecks.Run(Record); OrderingCycleChecks.Run(args[1], Record); TrialExclusionChecks.Run(args[1], Record);
    File.WriteAllText(Path.Combine(args[1], "result.json"), JsonSerializer.Serialize(new { Passed = results.Count,
        Failed = failures.Count, Checks = results, Failures = failures }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Ordering cycles and trial exclusions: {results.Count}/{results.Count + failures.Count}");
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 1 && args[0] == "--sorting-installation-checks")
{
    var results = new List<string>(); var failures = new List<string>();
    void Record(string name, Action test)
    {
        try { test(); results.Add(name); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex); }
    }
    SortingInstallationChecks.Run(Record);
    DuplicateCopyChecks.Run(Record);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Failed = failures.Count, Checks = results, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 2 && args[0] == "--completed-map-diagnostics-replay")
{
    MaintenanceDiagnosisChecks.ReplayCompletedMapReports(args[1]);
    return;
}

if (args.Length >= 1 && args[0] == "--maintenance-efficiency-checks")
{
    var results = new List<string>();
    MaintenanceEfficiencyChecks.Run((name, test) => { test(); results.Add(name); });
    if (args.Length == 2) MaintenanceEfficiencyChecks.Replay(args[1]);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length >= 1 && args[0] == "--cascading-type-load-checks")
{
    var results = new List<string>();
    CascadingTypeLoadChecks.Run((name, test) => { test(); results.Add(name); });
    if (args.Length == 2) CascadingTypeLoadChecks.Replay(args[1]);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length >= 1 && args[0] == "--mod-reset-checks")
{
    var results = new List<string>();
    GameModResetChecks.Run((name, test) => { test(); results.Add(name); });
    if (args.Length == 2) GameModResetChecks.Replay(args[1]);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}
if (args.Length == 3 && args[0] == "--mod-reset-probe")
{
    await GameModResetChecks.Probe(args[1], args[2]);
    return;
}

if (args.Length == 1 && args[0] == "--emergency-diagnostics-checks")
{
    var results = new List<string>();
    EmergencyDiagnosticsChecks.Run((name, test) => { test(); results.Add(name); });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length == 1 && args[0] == "--live-game-log-checks")
{
    var results = new List<string>();
    LiveGameLogChecks.Run((name, test) => { test(); results.Add(name); });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length == 1 && args[0] == "--offline-sorting-checks")
{
    var results = new List<string>();
    OfflineSortingChecks.Run((name, test) => { test(); results.Add(name); });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length == 1 && args[0] == "--helper-cleanup-checks")
{
    var results = new List<string>(); var failures = new List<string>();
    TestHelperCleanupChecks.Run((name, test) =>
    {
        try { test(); results.Add(name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); }
    });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Failed = failures.Count, Checks = results, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length >= 1 && args[0] == "--diagnostic-attribution-checks")
{
    var results = new List<string>();
    void Record(string name, Action test) { test(); results.Add(name); }
    DiagnosticAttributionChecks.Run(Record);
    MaintenanceProgressChecks.Run(Record);
    MaintenanceDiagnosisChecks.Run(Record);
    AiContextRetentionChecks.Run(Record);
    AiResponseFormatChecks.Run(Record);
    if (args.Length == 3) DiagnosticAttributionChecks.Replay(args[1], args[2]);
    if (args.Length == 2)
    {
        if (Directory.Exists(args[1])) MaintenanceProgressChecks.ReplayHistory(args[1]);
        else DiagnosticAttributionChecks.ReplayArchivedReport(args[1]);
    }
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length == 1 && args[0] == "--lifecycle-probe")
{
    Console.WriteLine("ready");
    Console.ReadLine();
    return;
}

if (args.Length == 1 && args[0] == "--ai-response-checks")
{
    var results = new List<string>(); var failures = new List<string>();
    void Record(string name, Action test)
    {
        try { test(); results.Add(name); }
        catch (Exception ex) { failures.Add(name + ": " + ex); }
    }
    DeepSeekCompatibilityChecks.Run(Record);
    DeepSeekOutputBudgetChecks.Run(Record);
    ProviderOutputLimitChecks.Run(Record);
    DeepSeekMaintenanceChecks.Run(Record);
    AiResponseFormatChecks.Run(Record);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Failed = failures.Count, Checks = results, Failures = failures }));
    Environment.ExitCode = failures.Count == 0 ? 0 : 1;
    return;
}

if (args.Length == 2 && args[0] == "--deepseek-diagnostic-replay")
{
    DeepSeekMaintenanceChecks.Replay(args[1]);
    return;
}

if (args.Length == 2 && args[0] == "--deepseek-live-reply-replay")
{
    DeepSeekMaintenanceChecks.ReplayProviderReply(args[1]);
    return;
}

if (args.Length == 1 && args[0] == "--ai-token-estimation-checks")
{
    var results = new List<string>();
    AiTokenEstimationChecks.Run((name, test) => { test(); results.Add(name); });
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length >= 1 && args[0] == "--save-import-checks")
{
    var results = new List<string>();
    SaveImportChecks.Run((name, test) => { test(); results.Add(name); });
    foreach (var path in args.Skip(1)) SaveImportChecks.Replay(path);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = results.Count, Checks = results }));
    return;
}

if (args.Length == 2 && args[0] == "--log-volume-probe")
{
    await LargeLogChecks.EmitAsync(args[1]);
    return;
}

if (args.Length == 1 && args[0] is "--insertion-ordering-checks" or "--automatic-preparation-checks")
{
    var results = new List<string>();
    void InsertionCheck(string name, Action test) { test(); results.Add(name); }
    InsertionChecks.Run(InsertionCheck);
    InsertionOrderingChecks.Run(InsertionCheck);
    AutomaticPreparationChecks.Run(InsertionCheck);
    AiContextRetentionChecks.Run(InsertionCheck);
    Console.WriteLine(JsonSerializer.Serialize(new { Passed = true, Checks = results }));
    return;
}

var checks = new List<string>();
var offlineFailures = new List<string>();
string Reply(object[] items, string operation = "search") => JsonSerializer.Serialize(new { Success = true, Operation = operation, Items = items });
object Item(string id = "123", uint app = 294100) => new { Id = id, Title = "中文 模组", ConsumerAppId = app };
void Check(string name, Action action)
{
    try { action(); checks.Add(name); }
    catch (Exception ex) { offlineFailures.Add(name + ": " + ex); Console.Error.WriteLine("FAIL " + name + ": " + ex); }
}
void Reject(string name, string json, int exit = 0) => Check(name, () =>
{
    try { SteamWorkshopClient.ParseSearchResult(json, exit); }
    catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
    throw new Exception(name);
});
Check("Chinese title and numeric ID preserved", () =>
{
    var result = SteamWorkshopClient.ParseSearchResult(Reply([Item()]), 0).Single();
    if (result.Id != "123" || result.Title != "中文 模组") throw new Exception("Result changed");
});
Check("Empty search is a valid no-match result", () =>
{ if (SteamWorkshopClient.ParseSearchResult(Reply([]), 0).Count != 0) throw new Exception("Unexpected match"); });
Reject("Unrelated app rejected", Reply([Item(app: 440)]));
Reject("Duplicate IDs rejected", Reply([Item(), Item()]));
Reject("Non-numeric IDs rejected", Reply([Item("../bad")]));
Reject("Non-canonical IDs rejected", Reply([Item("0123")]));
Reject("Wrong operation rejected", Reply([Item()], "subscribe"));
Reject("Process failure rejected", Reply([Item()]), 1);
Reject("Excessive results rejected", Reply(Enumerable.Range(1,51).Select(i => Item(i.ToString())).ToArray()));
Check("AccessDenied preserved for diagnosis", () =>
{
    try { SteamWorkshopClient.ParseResult("{\"Success\":false,\"Error\":\"Steam: k_EResultAccessDenied\"}", "enqueue", ["123"], 1); }
    catch (IOException ex) when (ex.Message.Contains("AccessDenied")) { return; }
    throw new Exception("Error lost");
});
Check("Unconfirmed subscription is never success", () =>
{
    try { SteamWorkshopClient.ParseResult("{\"Success\":true,\"Operation\":\"enqueue\",\"Items\":[{\"Id\":\"123\",\"Subscribed\":false,\"Installed\":false,\"Directory\":\"\"}]}", "enqueue", ["123"], 0); }
    catch (IOException) { return; }
    throw new Exception("Unconfirmed accepted");
});
DependencyChecks.Run(Check);
UnsubscribeProtocolChecks.Run(Check);
SteamActivityChecks.Run(Check);
OfflineSortingChecks.Run(Check);
DiagnosticSummaryChecks.Run(Check);
GameLifecycleChecks.Run(Check);
GameModResetChecks.Run(Check);
TestHelperCleanupChecks.Run(Check);
DuplicateInstallationChecks.Run(Check);
DuplicateCopyChecks.Run(Check);
AiContextRetentionChecks.Run(Check);
AutomaticLogChecks.Run(Check);
MaintenanceDiagnosisChecks.Run(Check);
DeepSeekOutputBudgetChecks.Run(Check);
ProviderOutputLimitChecks.Run(Check);
DiagnosticAttributionChecks.Run(Check);
CascadingTypeLoadChecks.Run(Check);
MaintenanceProgressChecks.Run(Check);
SuspectedModFailureChecks.Run(Check);
MaintenanceEfficiencyChecks.Run(Check);
LargeLogChecks.Run(Check);
AiResponseFormatChecks.Run(Check);
GameVersionCompatibilityChecks.Run(Check);
InsertionChecks.Run(Check);
InsertionOrderingChecks.Run(Check);
AutomaticPreparationChecks.Run(Check);
AiConnectionImportChecks.Run(Check);
AiServiceConfigurationChecks.Run(Check);
AiTokenEstimationChecks.Run(Check);
StorageMigrationChecks.Run(Check);
ReleaseUpdateChecks.Run(Check);
FastUpdateChecks.Run(Check);
SaveImportChecks.Run(Check);
if (args.Length == 2 && args[0] == "--diagnostic-replay") MaintenanceDiagnosisChecks.Replay(args[1]);
if (args.Length > 1 && args[0] == "--metadata-no-dependencies")
    DependencyChecks.CheckOptionalMetadata(args.Skip(1), Check);
if (args.Length == 2 && args[0] == "--live")
{
    var client = new SteamWorkshopClient(args[1]);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var results = await client.SearchAsync("RimTalk", timeout.Token);
    if (results.Count == 0 || results.Any(i => i.ConsumerAppId != 294100)) throw new Exception("Live search failed");
    checks.Add($"Live Steam search: {results.Count} RimWorld candidates, no subscription changes");
    var state = await client.QueryAsync("2009463077", timeout.Token);
    if (state.Count != 1) throw new Exception("Live query failed");
    checks.Add("Live known public item query succeeded");
    try { await client.QueryAsync("3598813474", timeout.Token); }
    catch (IOException ex) when (ex.Message.Contains("AccessDenied"))
    { checks.Add("Reported item: Steam AccessDenied reproduced with readable diagnostic"); }
}
Console.WriteLine(JsonSerializer.Serialize(new { Passed = checks.Count, Failed = offlineFailures.Count, Checks = checks, Failures = offlineFailures }, new JsonSerializerOptions { WriteIndented = true }));
Environment.ExitCode = offlineFailures.Count == 0 ? 0 : 1;

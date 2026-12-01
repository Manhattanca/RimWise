using RimWise.Integration.Steam;

internal static class SteamActivityChecks
{
    internal static void Run(Action<string, Action> check)
    {
        check("Steam activity classification never treats unknown state as idle", () =>
        {
            Assert(SteamActivityMonitor.Classify(false, true, false, false, false).State == SteamActivityState.NotRunning);
            Assert(SteamActivityMonitor.Classify(true, false, false, false, false).State == SteamActivityState.Unknown);
            Assert(SteamActivityMonitor.Classify(true, true, true, false, false).State == SteamActivityState.Busy);
            Assert(SteamActivityMonitor.Classify(true, true, false, true, false).State == SteamActivityState.Busy);
            Assert(SteamActivityMonitor.Classify(true, true, false, false, true).State == SteamActivityState.Busy);
            Assert(SteamActivityMonitor.Classify(true, true, false, false, false).State == SteamActivityState.Idle);
        });

        check("Steam app manifest activity flags include running games and update phases", () =>
        {
            Assert(!SteamActivityMonitor.HasActiveAppState(4)); // FullyInstalled only.
            Assert(SteamActivityMonitor.HasActiveAppState(8192)); // AppRunning.
            Assert(SteamActivityMonitor.HasActiveAppState(1048576)); // Downloading.
            Assert(SteamActivityMonitor.HasActiveAppState(4194304)); // Committing.
            Assert(!SteamActivityMonitor.HasActiveAppState(518)); // Fully installed, update required but paused.
            Assert(!SteamActivityMonitor.HasActiveAppState(1542)); // Update started but paused.
        });

        check("Steam client presence gate distinguishes Steam library and standalone game paths", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "RimWise steam path checks", Guid.NewGuid().ToString("N"));
            try
            {
                var steamGame = Path.Combine(root, "steamapps", "common", "RimWorld");
                var standalone = Path.Combine(root, "standalone", "RimWorld");
                Directory.CreateDirectory(steamGame);
                Directory.CreateDirectory(standalone);
                Assert(SteamWorkshopClient.IsSteamGameInstallation(steamGame));
                Assert(!SteamWorkshopClient.IsSteamGameInstallation(standalone));
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        check("Steam idle wait resets its stability window whenever activity returns", () =>
        {
            var sequence = new[]
            {
                SteamActivityState.NotRunning, SteamActivityState.Busy, SteamActivityState.Idle,
                SteamActivityState.Busy, SteamActivityState.Idle, SteamActivityState.Idle, SteamActivityState.Idle
            };
            var calls = 0;
            var progress = new CaptureProgress();
            using var cancellation = new CancellationTokenSource();
            try
            {
                SteamIdleCoordinator.WaitUntilIdleAsync(_ =>
                {
                    var state = sequence[Math.Min(calls++, sequence.Length - 1)];
                    if (calls == sequence.Length) cancellation.Cancel();
                    return Task.FromResult(new SteamActivityObservation(state, state.ToString()));
                }, progress, cancellation.Token, TimeSpan.FromMilliseconds(1), TimeSpan.FromHours(1))
                    .GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
            Assert(calls == sequence.Length && progress.Messages.Contains("Steam 暂无活动，正在确认空闲；确认后才会一次性提交取消订阅。"));
        });

        check("Steam idle wait is cancellable while waiting for startup or activity to end", () =>
        {
            using var cancellation = new CancellationTokenSource();
            var calls = 0;
            try
            {
                SteamIdleCoordinator.WaitUntilIdleAsync(_ =>
                {
                    calls++;
                    if (calls == 2) cancellation.Cancel();
                    return Task.FromResult(new SteamActivityObservation(SteamActivityState.NotRunning, "start Steam"));
                }, null, cancellation.Token, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1))
                    .GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { return; }
            throw new Exception("Steam wait did not observe cancellation");
        });
    }

    private sealed class CaptureProgress : IProgress<string>
    {
        public List<string> Messages { get; } = [];
        public void Report(string value) => Messages.Add(value);
    }

    private static void Assert(bool condition)
    {
        if (!condition) throw new Exception("Steam activity safety regression");
    }
}

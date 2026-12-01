using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Steamworks;

namespace RimWise.SteamBridge;

// This process has a fixed protocol, not a command runner. It loads only the bundled SDK.
internal static class Program
{
    private const uint RimWorld = 294100;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private sealed record Request(string Operation, string[] Ids, string? SearchText = null);
    private sealed record Item(string Id, bool Subscribed, bool Installed, string Directory,
        bool Downloading, bool DownloadPending, ulong BytesDownloaded, ulong BytesTotal);

    private static int Main()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        var initialized = false;
        try
        {
            var input = new StringBuilder();
            int ch;
            while ((ch = Console.Read()) >= 0 && ch != '\n')
            {
                if (input.Length >= 65536) throw new InvalidDataException("Steam 请求过大。");
                input.Append((char)ch);
            }
            var request = JsonSerializer.Deserialize<Request>(input.ToString(), Json) ?? throw new InvalidDataException("Steam 请求为空。");
            if (request.Operation is not ("ready" or "inventory" or "search" or "query" or "subscribe" or "enqueue" or "wait-download" or "unsubscribe" or "unsubscribe-many"
                    or "states" or "watch-downloads" or "enqueue-many" or "collection")
                || request.Ids is null || request.Ids.Length > 1000
                || request.Ids.Distinct(StringComparer.Ordinal).Count() != request.Ids.Length
                || request.Ids.Any(id => id.Length == 0 || !id.All(char.IsAsciiDigit) || !ulong.TryParse(id, out var n) || n == 0 || n.ToString() != id)
                || (request.Operation is "ready" or "inventory" or "search" ? request.Ids.Length != 0 : request.Ids.Length == 0)
                || request.Operation == "collection" && request.Ids.Length != 1
                || request.Operation == "search" && (string.IsNullOrWhiteSpace(request.SearchText)
                    || request.SearchText.Length > 200 || request.SearchText.Any(char.IsControl)))
                throw new InvalidDataException("Steam 操作或工坊编号无效。");
            // The user-scoped UGC interface must run in RimWorld's consumer AppID context.
            // Steam may briefly show that AppID as active while this helper is alive; it is not
            // a RimWorld process. Keep calls batched and let this short-lived helper shut down.
            Environment.SetEnvironmentVariable("SteamAppId", RimWorld.ToString());
            Environment.SetEnvironmentVariable("SteamGameId", RimWorld.ToString());
            if (!SteamAPI.IsSteamRunning()) throw new IOException("请先启动 Steam 并登录。");
            if (!(initialized = SteamAPI.Init())) throw new IOException("Steam 接口初始化失败；请确认 Steam 正在运行且已登录。");
            if (!SteamUser.BLoggedOn() || SteamUtils.GetAppID().m_AppId != RimWorld
                || !SteamApps.BIsSubscribedApp(new AppId_t(RimWorld)))
                throw new IOException("当前 Steam 账户未登录或没有环世界使用权。");
            if (request.Operation == "ready")
                Write(new { Kind = "result", Success = true, Operation = "ready", Items = Array.Empty<Item>() });
            else if (request.Operation == "search") Search(request.SearchText!.Trim());
            else if (request.Operation == "inventory")
            {
                var count = SteamUGC.GetNumSubscribedItems();
                if (count > 100000) throw new IOException("Steam 订阅清单过大。");
                var ids = new PublishedFileId_t[count];
                var actual = SteamUGC.GetSubscribedItems(ids, count);
                if (actual > count || SteamUGC.GetNumSubscribedItems() != actual) throw new IOException("Steam 订阅清单正在变化，请稍后重试。");
                Write(new { Kind = "result", Success = true, Operation = request.Operation,
                    Items = ids.Take((int)actual).Select(State).ToArray() });
            }
            else if (request.Operation == "watch-downloads") WatchDownloads(request.Ids.Select(text => new PublishedFileId_t(ulong.Parse(text))).ToArray());
            else if (request.Operation is "states" or "enqueue-many" or "collection")
            {
                var requested = request.Ids.Select(text => new PublishedFileId_t(ulong.Parse(text))).ToArray();
                var items = request.Operation == "collection" ? CollectionItems(requested[0]) : requested;
                if (request.Operation == "enqueue-many") EnqueueMissing(items, requested[0]);
                Write(new { Kind = "result", Success = true, Operation = request.Operation,
                    CollectionId = request.Operation == "collection" ? request.Ids[0] : null,
                    Items = items.Select(State).ToArray() });
            }
            else if (request.Operation == "unsubscribe-many")
                UnsubscribeMany(request.Ids.Select(text => new PublishedFileId_t(ulong.Parse(text))).ToArray());
            else
            {
                var results = new List<Item>();
                foreach (var text in request.Ids)
                {
                    var id = new PublishedFileId_t(ulong.Parse(text));
                    VerifyItem(id);
                    if (request.Operation == "subscribe") SubscribeAndDownload(id);
                    else if (request.Operation == "enqueue") Subscribe(id);
                    else if (request.Operation == "wait-download") WaitForDownload(id);
                    else if (request.Operation == "unsubscribe") Unsubscribe(id);
                    results.Add(State(id));
                }
                Write(new { Kind = "result", Success = true, Operation = request.Operation, Items = results });
            }
            return 0;
        }
        catch (Exception ex)
        {
            Write(new { Kind = "result", Success = false, Error = ex.Message });
            return 1;
        }
        finally { if (initialized) SteamAPI.Shutdown(); }
    }

    // Read and validate collection membership before the caller enqueues only unsubscribed children.
    private static PublishedFileId_t[] CollectionItems(PublishedFileId_t collection)
    {
        var seen = new HashSet<PublishedFileId_t>();
        var leaves = new List<PublishedFileId_t>();
        var pending = new Queue<(PublishedFileId_t Id, int Depth)>();
        pending.Enqueue((collection, 0));
        while (pending.Count > 0)
        {
            var batch = new Dictionary<PublishedFileId_t, int>();
            while (batch.Count < 100 && pending.TryDequeue(out var entry))
            {
                if (!seen.Add(entry.Id)) continue;
                if (seen.Count > 11000 || entry.Depth > 8) throw new IOException("工坊合集过大或嵌套过深，未提交订阅。");
                batch.Add(entry.Id, entry.Depth);
            }
            if (batch.Count == 0) continue;
            var query = SteamUGC.CreateQueryUGCDetailsRequest(batch.Keys.ToArray(), (uint)batch.Count);
            if (query == UGCQueryHandle_t.Invalid) throw new IOException("无法读取工坊合集。");
            try
            {
                if (!SteamUGC.SetReturnChildren(query, true)) throw new IOException("Steam 未接受合集内容查询。");
                var reply = Wait<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(query), TimeSpan.FromSeconds(60));
                if (reply.m_eResult != EResult.k_EResultOK || reply.m_handle != query || reply.m_unNumResultsReturned > batch.Count)
                    throw new IOException("无法核对环世界工坊合集，未提交订阅。");
                for (uint index = 0; index < reply.m_unNumResultsReturned; index++)
                {
                    if (!SteamUGC.GetQueryUGCResult(query, index, out var details)) continue;
                    if (!batch.Remove(details.m_nPublishedFileId, out var depth))
                        throw new IOException("无法核对环世界工坊合集，未提交订阅。");
                    if (details.m_eResult != EResult.k_EResultOK || details.m_nConsumerAppID.m_AppId != RimWorld)
                    {
                        Progress(collection, "已跳过无法访问或不属于环世界的合集项目，其他可用模组仍会补全订阅。");
                        continue;
                    }
                    if ((int)details.m_eFileType == 2)
                    {
                        if (details.m_unNumChildren > 10000) throw new IOException("工坊合集超过 10000 项，未提交订阅。");
                        var children = new PublishedFileId_t[details.m_unNumChildren];
                        if (children.Length > 0 && !SteamUGC.GetQueryUGCChildren(query, index, children, (uint)children.Length))
                            throw new IOException("Steam 未返回完整合集内容，未提交订阅。");
                        foreach (var child in children)
                        {
                            if (child.m_PublishedFileId == 0) throw new IOException("合集包含无效编号，未提交订阅。");
                            pending.Enqueue((child, depth + 1));
                        }
                    }
                    else
                    {
                        if (depth == 0)
                            throw new IOException("绑定项目不是模组合集或包含不支持的项目，未提交订阅。");
                        if ((int)details.m_eFileType != 0) continue;
                        leaves.Add(details.m_nPublishedFileId);
                        if (leaves.Count > 10000) throw new IOException("工坊合集超过 10000 个模组，未提交订阅。");
                    }
                }
            }
            finally { SteamUGC.ReleaseQueryUGCRequest(query); }
        }
        return leaves.ToArray();
    }

    private static void EnqueueMissing(PublishedFileId_t[] ids, PublishedFileId_t progressId, bool verified = false)
    {
        var missing = ids.Where(id => !State(id).Subscribed).ToArray();
        // Validate in one SDK query, before any subscription is changed.
        if (missing.Length > 0 && !verified)
        {
            var query = SteamUGC.CreateQueryUGCDetailsRequest(missing, (uint)missing.Length);
            if (query == UGCQueryHandle_t.Invalid) throw new IOException("无法核对工坊项目。");
            try
            {
                var reply = Wait<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(query), TimeSpan.FromSeconds(60));
                if (reply.m_eResult != EResult.k_EResultOK || reply.m_handle != query || reply.m_unNumResultsReturned > missing.Length)
                    throw new IOException("Steam 未返回完整工坊资料，未提交订阅。");
                var expected = missing.ToHashSet();
                var available = new HashSet<PublishedFileId_t>();
                for (uint i = 0; i < reply.m_unNumResultsReturned; i++)
                {
                    if (!SteamUGC.GetQueryUGCResult(query, i, out var details)) continue;
                    if (!expected.Remove(details.m_nPublishedFileId))
                        throw new IOException("工坊资料无效或不属于环世界，未提交订阅。");
                    if (details.m_eResult == EResult.k_EResultOK && details.m_nConsumerAppID.m_AppId == RimWorld && (int)details.m_eFileType == 0)
                        available.Add(details.m_nPublishedFileId);
                }
                if (available.Count < missing.Length)
                    Progress(progressId, $"已跳过 {missing.Length - available.Count} 个无法访问或不属于环世界的工坊项目，继续订阅其他模组。");
                missing = missing.Where(available.Contains).ToArray();
            }
            finally { SteamUGC.ReleaseQueryUGCRequest(query); }
        }
        var count = 0;
        foreach (var batch in missing.Chunk(32))
        {
            var calls = new List<CallResult<RemoteStorageSubscribePublishedFileResult_t>>();
            var completed = 0;
            var failed = false;
            try
            {
                foreach (var id in batch)
                {
                    var call = SteamUGC.SubscribeItem(id);
                    if (call == SteamAPICall_t.Invalid) { failed = true; completed++; continue; }
                    var callback = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create((reply, failure) =>
                    { failed |= failure || reply.m_eResult != EResult.k_EResultOK || reply.m_nPublishedFileId != id; completed++; });
                    calls.Add(callback);
                    callback.Set(call);
                }
                try { PumpUntil(() => completed == batch.Length, TimeSpan.FromSeconds(60)); }
                catch (TimeoutException) { failed = true; }
                if (failed) Progress(progressId, "部分模组无法订阅，已跳过；已接收的订阅仍保留，继续处理其他模组。");
                count += batch.Length;
                Progress(progressId, $"正在补全未订阅模组（{count}/{missing.Length}），已订阅项自动跳过");
            }
            finally { foreach (var call in calls) call.Dispose(); }
        }
        Progress(progressId, "订阅请求已处理；请等待 Steam 下载完成，未能下载的模组会在导入完成后提示。");
    }

    private static void Search(string text)
    {
        var query = SteamUGC.CreateQueryAllUGCRequest(EUGCQuery.k_EUGCQuery_RankedByTextSearch,
            EUGCMatchingUGCType.k_EUGCMatchingUGCType_Items, new AppId_t(0), new AppId_t(RimWorld), 1);
        if (query == UGCQueryHandle_t.Invalid) throw new IOException("无法创建 Steam 工坊搜索。");
        try
        {
            if (!SteamUGC.SetSearchText(query, text)) throw new IOException("Steam 未接受搜索关键词。");
            var reply = Wait<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(query), TimeSpan.FromSeconds(60));
            if (reply.m_eResult != EResult.k_EResultOK || reply.m_handle != query || reply.m_unNumResultsReturned > 50)
                throw new IOException("Steam 工坊搜索失败：" + reply.m_eResult);
            var items = new List<object>();
            for (uint i = 0; i < reply.m_unNumResultsReturned; i++)
            {
                if (!SteamUGC.GetQueryUGCResult(query, i, out var item) || item.m_eResult != EResult.k_EResultOK
                    || item.m_nConsumerAppID.m_AppId != RimWorld || item.m_nPublishedFileId.m_PublishedFileId == 0) continue;
                items.Add(new { Id = item.m_nPublishedFileId.ToString(), Title = item.m_rgchTitle,
                    ConsumerAppId = item.m_nConsumerAppID.m_AppId });
            }
            Write(new { Kind = "result", Success = true, Operation = "search", Items = items });
        }
        finally { SteamUGC.ReleaseQueryUGCRequest(query); }
    }

    private static void VerifyItem(PublishedFileId_t id)
    {
        var query = SteamUGC.CreateQueryUGCDetailsRequest([id], 1);
        if (query == UGCQueryHandle_t.Invalid) throw new IOException("无法创建工坊资料查询。");
        try
        {
            var reply = Wait<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(query), TimeSpan.FromSeconds(60));
            if (reply.m_eResult != EResult.k_EResultOK || reply.m_handle != query || reply.m_unNumResultsReturned != 1)
                throw new IOException($"Steam 工坊资料查询未完成：{reply.m_eResult}，返回 {reply.m_unNumResultsReturned} 项（编号 {id}）；未变更订阅。");
            if (!SteamUGC.GetQueryUGCResult(query, 0, out var details))
                throw new IOException($"Steam 未提供工坊详情（编号 {id}）；未变更订阅。");
            if (details.m_eResult != EResult.k_EResultOK)
                throw new IOException($"Steam 无法读取工坊项目：{details.m_eResult}（编号 {id}）；可能已隐藏、删除或暂时不可访问，未变更订阅。");
            if (details.m_nPublishedFileId != id || details.m_nConsumerAppID.m_AppId != RimWorld)
                throw new IOException($"Steam 工坊项目不匹配：请求 {id}，返回 {details.m_nPublishedFileId}，所属游戏 {details.m_nConsumerAppID.m_AppId}；未变更订阅。");
        }
        finally { SteamUGC.ReleaseQueryUGCRequest(query); }
    }

    private static void SubscribeAndDownload(PublishedFileId_t id)
    {
        Subscribe(id);
        WaitForDownload(id);
    }

    // Confirm subscription without waiting for content. A collection queues every item before monitoring downloads.
    private static void Subscribe(PublishedFileId_t id)
    {
        Progress(id, "正在订阅");
        var reply = Wait<RemoteStorageSubscribePublishedFileResult_t>(SteamUGC.SubscribeItem(id), TimeSpan.FromSeconds(60));
        if (reply.m_eResult != EResult.k_EResultOK || reply.m_nPublishedFileId != id)
            throw new IOException("Steam 未确认订阅成功：" + reply.m_eResult);
        PumpUntil(() => State(id).Subscribed, TimeSpan.FromSeconds(15));
        Progress(id, "Steam 已确认订阅，等待下载");
    }

    private static void WatchDownloads(PublishedFileId_t[] ids)
    {
        var watched = ids.ToHashSet();
        var failed = new HashSet<PublishedFileId_t>();
        bool changed = true;
        using var callback = Callback<DownloadItemResult_t>.Create(result =>
        {
            if (result.m_unAppID.m_AppId != RimWorld || !watched.Contains(result.m_nPublishedFileId)) return;
            if (result.m_eResult != EResult.k_EResultOK) failed.Add(result.m_nPublishedFileId);
            changed = true;
        });
        var refresh = Stopwatch.StartNew();
        while (true)
        {
            SteamAPI.RunCallbacks();
            if (!SteamAPI.IsSteamRunning() || !SteamUser.BLoggedOn())
                throw new IOException("Steam 已关闭或断开登录，未完成的下载已跳过。");
            if (changed || refresh.ElapsedMilliseconds >= 1000)
            {
                changed = false; refresh.Restart();
                var items = ids.Select(State).ToArray();
                var waiting = items.Where((s, i) => !s.Installed && !failed.Contains(ids[i]) && (s.Subscribed || s.DownloadPending || s.Downloading)).ToArray();
                if (waiting.Length == 0)
                {
                    Write(new { Kind = "result", Success = true, Operation = "watch-downloads", Items = items });
                    return;
                }
                Progress(ids[0], $"请等待创意工坊下载完成（本批已安装 {items.Count(s => s.Installed)}/{ids.Length}，排队 {waiting.Count(s => s.DownloadPending && !s.Downloading)}，下载中 {waiting.Count(s => s.Downloading)}）…");
            }
            Thread.Sleep(100);
        }
    }

    private static void WaitForDownload(PublishedFileId_t id)
    {
        if (!State(id).Subscribed) throw new IOException("Steam 尚未确认订阅，未开始等待下载。");
        DownloadItemResult_t? completed = null;
        using var callback = Callback<DownloadItemResult_t>.Create(result =>
        { if (result.m_nPublishedFileId == id && result.m_unAppID.m_AppId == RimWorld) completed = result; });
        // An already-current installation may not produce a new download callback.
        if (!State(id).Installed && !SteamUGC.DownloadItem(id, true)) throw new IOException("Steam 拒绝下载；订阅已保留。");
        var watch = Stopwatch.StartNew();
        long lastReport = -1;
        while (true)
        {
            SteamAPI.RunCallbacks();
            if (completed is { } result && result.m_eResult != EResult.k_EResultOK)
                throw new IOException("Steam 下载失败：" + result.m_eResult + "；订阅已保留。");
            if (State(id) is { Subscribed: true, Installed: true }) break;
            if (watch.Elapsed > TimeSpan.FromMinutes(15)) throw new TimeoutException("Steam 下载尚未完成；订阅已保留，恢复时将重新查询。");
            if (watch.ElapsedMilliseconds / 1000 != lastReport)
            {
                lastReport = watch.ElapsedMilliseconds / 1000;
                SteamUGC.GetItemDownloadInfo(id, out var bytes, out var total);
                Write(new { Kind = "progress", Id = id.ToString(), Message = "正在下载", Bytes = bytes, Total = total });
            }
            Thread.Sleep(50);
        }
        Progress(id, "下载完成并已核对安装状态");
    }

    private static void Unsubscribe(PublishedFileId_t id)
    {
        Progress(id, "正在取消订阅");
        var reply = Wait<RemoteStorageUnsubscribePublishedFileResult_t>(SteamUGC.UnsubscribeItem(id), TimeSpan.FromSeconds(60));
        if (reply.m_eResult != EResult.k_EResultOK || reply.m_nPublishedFileId != id)
            throw new IOException("Steam 未确认取消订阅：" + reply.m_eResult);
        PumpUntil(() => !State(id).Subscribed, TimeSpan.FromSeconds(15));
    }

    private sealed record UnsubscribeOutcome(bool Success, string? Error);

    // Batch validation and bounded parallel API calls avoid starting Steamworks once per mod
    // and avoid a separate network metadata query for every selected item.
    private static void UnsubscribeMany(PublishedFileId_t[] ids)
    {
        var outcomes = ids.ToDictionary(id => id, _ => new UnsubscribeOutcome(false, "尚未处理。"));
        var eligible = new List<PublishedFileId_t>();
        // Steam's UGC details query has a per-request item limit. Keep these metadata
        // validations small, but do them inside the same already-running bridge session.
        foreach (var detailBatch in ids.Chunk(32))
        {
            var detailsQuery = SteamUGC.CreateQueryUGCDetailsRequest(detailBatch, (uint)detailBatch.Length);
            if (detailsQuery == UGCQueryHandle_t.Invalid)
            {
                foreach (var id in detailBatch) outcomes[id] = new(false, "无法创建工坊项目核验请求，未修改订阅。");
                continue;
            }
            try
            {
                var reply = Wait<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(detailsQuery), TimeSpan.FromSeconds(60));
                if (reply.m_eResult != EResult.k_EResultOK || reply.m_handle != detailsQuery || reply.m_unNumResultsReturned > detailBatch.Length)
                    throw new IOException($"Steam 未返回完整工坊资料：{reply.m_eResult}，未修改订阅。");
                var expected = detailBatch.ToHashSet();
                for (uint index = 0; index < reply.m_unNumResultsReturned; index++)
                {
                    if (!SteamUGC.GetQueryUGCResult(detailsQuery, index, out var details)) continue;
                    if (!expected.Remove(details.m_nPublishedFileId))
                        throw new IOException("Steam 返回了重复或无关工坊项目，未修改订阅。");
                    if (details.m_eResult != EResult.k_EResultOK)
                        outcomes[details.m_nPublishedFileId] = new(false, $"Steam 无法读取项目详情：{details.m_eResult}，未修改订阅。");
                    else if (details.m_nConsumerAppID.m_AppId != RimWorld)
                        outcomes[details.m_nPublishedFileId] = new(false, "项目不属于环世界，未修改订阅。");
                    else eligible.Add(details.m_nPublishedFileId);
                }
                foreach (var id in expected) outcomes[id] = new(false, "Steam 未返回此项目详情，未修改订阅。");
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
            {
                foreach (var id in detailBatch) outcomes[id] = new(false, ex.Message);
            }
            finally { SteamUGC.ReleaseQueryUGCRequest(detailsQuery); }
        }

        var subscribed = new HashSet<PublishedFileId_t>();
        try { subscribed = SubscribedItemIds(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            eligible.Clear();
            foreach (var id in ids) outcomes[id] = new(false, "无法读取 Steam 订阅清单，未修改订阅：" + ex.Message);
        }
        var toUnsubscribe = new List<PublishedFileId_t>();
        foreach (var id in eligible)
            if (subscribed.Contains(id)) toUnsubscribe.Add(id);
            else outcomes[id] = new(true, null);

        // Queue every independent unsubscribe request in this helper session, then wait for
        // their callbacks as one group. Waiting for each group and re-reading every item after
        // each group kept Steam's game-activity marker alive much longer on large selections.
        var callbacks = new List<CallResult<RemoteStorageUnsubscribePublishedFileResult_t>>(toUnsubscribe.Count);
        var settled = new HashSet<PublishedFileId_t>();
        var accepted = new HashSet<PublishedFileId_t>();
        var callbackCount = 0;
        try
        {
            for (var index = 0; index < toUnsubscribe.Count; index++)
            {
                var id = toUnsubscribe[index];
                if (index == 0 || (index + 1) % 16 == 0 || index == toUnsubscribe.Count - 1)
                    Progress(id, $"正在批量提交取消订阅请求（{index + 1}/{toUnsubscribe.Count}）");
                var call = SteamUGC.UnsubscribeItem(id);
                if (call == SteamAPICall_t.Invalid)
                {
                    outcomes[id] = new(false, "Steam 拒绝了取消订阅请求。");
                    continue;
                }
                var callback = CallResult<RemoteStorageUnsubscribePublishedFileResult_t>.Create((reply, failed) =>
                {
                    settled.Add(id);
                    callbackCount++;
                    if (failed || reply.m_eResult != EResult.k_EResultOK || reply.m_nPublishedFileId != id)
                    {
                        outcomes[id] = new(false, "Steam 未确认取消订阅：" + (failed ? "回调失败。" : reply.m_eResult.ToString()));
                    }
                    else
                    {
                        outcomes[id] = new(false, "Steam 已接收请求，正在核对订阅状态。");
                        accepted.Add(id);
                    }
                });
                callbacks.Add(callback);
                callback.Set(call);
            }

            // Wait once for the entire set, not once per item/group.
            try { PumpUntil(() => callbackCount == callbacks.Count, TimeSpan.FromSeconds(30)); }
            catch (TimeoutException)
            {
                foreach (var id in toUnsubscribe.Where(id => !settled.Contains(id) && outcomes[id].Error == "尚未处理。"))
                    outcomes[id] = new(false, "等待 Steam 批量确认取消订阅超时；该项结果未确认，请刷新后核对。");
            }

            // Verify successful callbacks with one subscription-list snapshot instead of
            // GetItemState per mod. Retry briefly only if Steam has not refreshed the list yet.
            var awaitingState = accepted.ToHashSet();
            var stateWatch = Stopwatch.StartNew();
            while (awaitingState.Count > 0 && stateWatch.Elapsed < TimeSpan.FromSeconds(5))
            {
                try
                {
                    var current = SubscribedItemIds();
                    foreach (var id in awaitingState.Where(id => !current.Contains(id)).ToArray())
                    {
                        awaitingState.Remove(id);
                        outcomes[id] = new(true, null);
                        Progress(id, "已确认取消订阅");
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    foreach (var id in awaitingState) outcomes[id] = new(false, "无法核对取消订阅状态：" + ex.Message);
                    awaitingState.Clear();
                    break;
                }
                if (awaitingState.Count > 0) Thread.Sleep(100);
            }
            foreach (var id in awaitingState)
                outcomes[id] = new(false, "Steam 已接收请求，但订阅清单仍包含此项目；请刷新后核对。");
        }
        finally { foreach (var callback in callbacks) callback.Dispose(); }

        foreach (var id in ids.Where(id => outcomes[id].Error == "尚未处理。"))
            outcomes[id] = new(false, "操作未能确认。");
        foreach (var id in ids.Where(id => !outcomes[id].Success))
            Progress(id, "未完成：" + outcomes[id].Error);
        Write(new { Kind = "result", Success = true, Operation = "unsubscribe-many",
            Items = ids.Select(id => new { Id = id.ToString(), outcomes[id].Success, outcomes[id].Error }).ToArray() });
    }

    private static Item State(PublishedFileId_t id)
    {
        var state = (EItemState)SteamUGC.GetItemState(id);
        var installed = state.HasFlag(EItemState.k_EItemStateInstalled)
            && !state.HasFlag(EItemState.k_EItemStateNeedsUpdate)
            && !state.HasFlag(EItemState.k_EItemStateDownloading)
            && !state.HasFlag(EItemState.k_EItemStateDownloadPending);
        var directory = "";
        if (installed) installed = SteamUGC.GetItemInstallInfo(id, out _, out directory, 32768, out _)
            && !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory);
        SteamUGC.GetItemDownloadInfo(id, out var bytes, out var total);
        return new(id.ToString(), state.HasFlag(EItemState.k_EItemStateSubscribed), installed, directory,
            state.HasFlag(EItemState.k_EItemStateDownloading), state.HasFlag(EItemState.k_EItemStateDownloadPending), bytes, total);
    }

    private static HashSet<PublishedFileId_t> SubscribedItemIds()
    {
        var count = SteamUGC.GetNumSubscribedItems();
        if (count > 100000) throw new IOException("Steam 订阅清单过大。");
        var ids = new PublishedFileId_t[count];
        var actual = SteamUGC.GetSubscribedItems(ids, count);
        if (actual > count || SteamUGC.GetNumSubscribedItems() != actual)
            throw new IOException("Steam 订阅清单正在变化，请稍后重试。");
        return ids.Take((int)actual).ToHashSet();
    }

    private static T Wait<T>(SteamAPICall_t call, TimeSpan timeout) where T : struct
    {
        if (call == SteamAPICall_t.Invalid) throw new IOException("Steam 拒绝接口请求。");
        var done = false; var failed = false; T reply = default;
        using var callback = CallResult<T>.Create((value, failure) => { reply = value; failed = failure; done = true; });
        callback.Set(call);
        PumpUntil(() => done, timeout);
        if (failed) throw new IOException("Steam 网络请求失败；操作结果需重新查询。");
        return reply;
    }

    private static void PumpUntil(Func<bool> done, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            SteamAPI.RunCallbacks();
            if (done()) return;
            if (watch.Elapsed >= timeout) throw new TimeoutException("Steam 未及时确认操作结果；请刷新查询，不应当作成功。");
            Thread.Sleep(50);
        }
    }
    private static void Progress(PublishedFileId_t id, string message) => Write(new { Kind = "progress", Id = id.ToString(), Message = message });
    private static void Write(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
}

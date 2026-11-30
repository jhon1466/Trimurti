using System.Text.Json;

namespace Trimūrti.Server.Protocol.Handlers;

/// <summary>Exchanges currency/items (15022 -> 15023).</summary>
public sealed class CurrencyExchangeHandler(GameAccountRepository accounts, ProtoCodec codec) : IGameCommandHandler
{
    public uint Command => 15022;

    public async ValueTask<IReadOnlyList<GameResponse>> HandleAsync(GameRequest request, CancellationToken cancellationToken)
    {
        var exchangeId = HandlerHelpers.ReadUInt(request.Body, "exchange_id");
        var num = Math.Max(1u, HandlerHelpers.ReadUInt(request.Body, "num", 1));
        if (exchangeId == 0) return [HandlerHelpers.ResultOnly(codec, request, 15023, 2)];

        var grants = new (long, long)[] { (2, 1000L * num) };
        var ok = await accounts.ConsumeAndGrantAsync(request.AccountId, [(1, 10L * num)], grants, cancellationToken);
        return [
            HandlerHelpers.Reply(codec, request, 15023, new Dictionary<string, object?>
            {
                ["result"] = ok ? 0u : 2u,
                ["reward_list"] = ok ? HandlerHelpers.ToItemNetRecList(grants) : Array.Empty<object>()
            })
        ];
    }
}

/// <summary>Uses consumable items from inventory (17012 -> 17013): coolants (20001..20028), coin boxes (22001..22004),
/// fixed supply packs and selector gift boxes from ItemCfg (item_use_cfg.json).</summary>
public sealed class UseItemHandler(GameAccountRepository accounts, SourceGameConfig config, ProtoCodec codec) : IGameCommandHandler
{
    public UseItemHandler(GameAccountRepository accounts, ProtoCodec codec) : this(accounts, new SourceGameConfig(), codec) { }

    public uint Command => 17012;

    public async ValueTask<IReadOnlyList<GameResponse>> HandleAsync(GameRequest request, CancellationToken cancellationToken)
    {
        var entries = ReadUseItems(request.Body);
        if (entries.Count == 0) return [HandlerHelpers.ResultOnly(codec, request, 17013, 2)];

        var costs = entries.GroupBy(e => e.ItemId).Select(g => (g.Key, g.Sum(x => x.Count))).ToArray();
        var rawGrants = new List<(long ItemId, long Count)>();
        var cfg = config.Get("item_use_cfg.json");
        var drops = config.Get("drop_cfg.json");

        foreach (var (itemId, count, picks) in entries)
        {
            if (cfg is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(itemId.ToString(), out var entry))
            {
                var subType = entry.TryGetProperty("sub_type", out var st) && st.TryGetInt32(out var sv) ? sv : 0;
                var param = entry.TryGetProperty("param", out var p) ? p : default;
                ResolveUseRewards(subType, param, count, picks, drops, rawGrants);
            }
            else
            {
                rawGrants.Add(itemId == 30001 ? (4L, 60L * count) : (2L, 500L * count));
            }
        }

        var grants = rawGrants.Where(g => g.ItemId > 0 && g.Count > 0)
            .GroupBy(g => g.ItemId)
            .Select(g => (g.Key, g.Sum(x => x.Count)))
            .ToArray();

        var ok = await accounts.ConsumeAndGrantAsync(request.AccountId, costs, grants, cancellationToken);
        if (!ok) return [HandlerHelpers.ResultOnly(codec, request, 17013, 2)];

        var touched = costs.Select(c => c.Item1).Concat(grants.Select(g => g.Item1));
        var frames = await InventorySync.FramesAsync(accounts, codec, request, touched, cancellationToken);
        frames.Add(HandlerHelpers.Reply(codec, request, 17013, new Dictionary<string, object?>
        {
            ["result"] = 0u,
            ["drop_list"] = HandlerHelpers.ToItemNetRecList(grants)
        }));
        return frames;
    }

    private static List<(long ItemId, long Count, List<long> Picks)> ReadUseItems(IReadOnlyDictionary<string, object?> body)
    {
        var list = new List<(long, long, List<long>)>();
        if (!body.TryGetValue("use_item_list", out var raw) || raw is not System.Collections.IEnumerable seq) return list;
        foreach (var item in seq)
        {
            if (item is not IReadOnlyDictionary<string, object?> dict) continue;
            var info = dict.TryGetValue("item_info", out var nested) && nested is IReadOnlyDictionary<string, object?> nd ? nd : dict;
            long id = info.TryGetValue("item_id", out var iv) || info.TryGetValue("id", out iv) ? ToLong(iv) : 0;
            long num = info.TryGetValue("item_num", out var nv) || info.TryGetValue("num", out nv) ? ToLong(nv) : 0;
            if (id <= 0 || num <= 0) continue;
            var picks = new List<long>();
            if (dict.TryGetValue("use_list", out var ul) && ul is System.Collections.IEnumerable pseq && ul is not string)
            {
                foreach (var p in pseq)
                {
                    var pv = ToLong(p);
                    if (pv > 0) picks.Add(pv);
                }
            }
            list.Add((id, num, picks));
        }
        return list;
    }

    private static void ResolveUseRewards(int subType, JsonElement param, long count, List<long> picks, JsonElement? drops, List<(long, long)> output)
    {
        // Selector gift boxes: param = [[itemId, itemCount], ...], picks = 1-based index or itemId.
        if (subType is 504 or 506 or 508 or 514 or 515 or 516 or 517 && param.ValueKind == JsonValueKind.Array)
        {
            var options = InventorySync.Pairs(param);
            if (options.Count == 0) return;
            var chosen = options[0];
            if (picks.Count > 0)
            {
                var p0 = picks[0];
                if (p0 >= 1 && p0 <= options.Count) chosen = options[(int)p0 - 1];
                else if (options.FirstOrDefault(o => o.Item1 == p0) is { Item1: > 0 } byId) chosen = byId;
            }
            output.Add((chosen.Item1, chosen.Item2 * count));
            return;
        }

        // Weighted random box: param = [[itemId, itemCount, weight], ...].
        if (subType == 513 && param.ValueKind == JsonValueKind.Array)
        {
            var pool = param.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.Array && x.GetArrayLength() >= 3)
                .Select(x => (Id: x[0].GetInt64(), Num: x[1].GetInt64(), W: Math.Max(1, x[2].GetInt32())))
                .ToArray();
            if (pool.Length == 0) return;
            var total = pool.Sum(x => x.W);
            for (var i = 0; i < count; i++)
            {
                var roll = Random.Shared.Next(1, total + 1);
                var acc = 0;
                foreach (var x in pool)
                {
                    acc += x.W;
                    if (roll <= acc) { output.Add((x.Id, x.Num)); break; }
                }
            }
            return;
        }

        // Drop-library box: param = [dropLibId].
        if (subType is 507 or 512 && param.ValueKind == JsonValueKind.Array && param.GetArrayLength() >= 1
            && drops is { ValueKind: JsonValueKind.Object } dropRoot
            && dropRoot.TryGetProperty(param[0].ToString(), out var lib))
        {
            var weights = lib.TryGetProperty("weight", out var w) && w.ValueKind == JsonValueKind.Array
                ? w.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Array && x.GetArrayLength() >= 3).ToArray()
                : [];
            var randoms = lib.TryGetProperty("random", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Array && x.GetArrayLength() >= 2).ToArray()
                : [];
            for (var i = 0; i < count; i++)
            {
                foreach (var e in randoms)
                    if (e.GetArrayLength() < 3 || e[2].GetInt32() >= 100 || Random.Shared.Next(1, 101) <= e[2].GetInt32())
                        output.Add((e[0].GetInt64(), e[1].GetInt64()));
                if (weights.Length > 0)
                {
                    var total = weights.Sum(x => Math.Max(1, x[2].GetInt32()));
                    var roll = Random.Shared.Next(1, total + 1);
                    var acc = 0;
                    foreach (var x in weights)
                    {
                        acc += Math.Max(1, x[2].GetInt32());
                        if (roll <= acc) { output.Add((x[0].GetInt64(), x[1].GetInt64())); break; }
                    }
                }
            }
            return;
        }

        // Fixed pair list: coolants (401/403), coin boxes (402), fixed packs (501/518).
        var pairs = InventorySync.Pairs(param);
        if (pairs.Count > 0)
        {
            foreach (var (id, num) in pairs) output.Add((id, num * count));
            return;
        }

        output.Add((2L, 500L * count));
    }

    private static long ToLong(object? value)
    {
        if (value is null) return 0;
        try { return Convert.ToInt64(value); }
        catch { return 0; }
    }
}

/// <summary>Monthly card daily claim (34024 -> 34025). Ported from Alpha-Persei MonthCardSignOp.</summary>
public sealed class MonthCardClaimHandler(GameAccountRepository accounts, ProtoCodec codec) : IGameCommandHandler
{
    public uint Command => 34024;

    public async ValueTask<IReadOnlyList<GameResponse>> HandleAsync(GameRequest request, CancellationToken cancellationToken)
    {
        var granted = await accounts.ClaimMonthCardDailyAsync(request.AccountId, cancellationToken);
        var rewards = granted
            ? new object[] { new Dictionary<string, object?> { ["item_id"] = 1u, ["item_num"] = 90u } }
            : Array.Empty<object>();
        await accounts.TryClaimTodayAsync(request.AccountId, "monthcard_day", cancellationToken);
        var frames = await InventorySync.FramesAsync(accounts, codec, request, [1], cancellationToken);
        // Alpha-Persei MonthCardSignOp always sends 59009 before 34025 (the client's newbie monthly-card state).
        frames.Add(CardState.Push(request, 59009, CardState.NewbieRecharge(codec)));
        frames.Add(HandlerHelpers.Reply(codec, request, 34025, new Dictionary<string, object?>
        {
            ["result"] = 0u, ["is_sign"] = 1u, ["reward_list"] = rewards
        }));
        return frames;
    }
}

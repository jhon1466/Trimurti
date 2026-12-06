namespace Trimūrti.Server.Protocol.Handlers;

/// <summary>Inventory refresh pushes sent after a grant or cost, plus item_net_rec reward lists.</summary>
internal static class InventorySync
{
    private static readonly SourceGameConfig Config = new();

    /// <summary>
    /// One 17023 (ItemAction.ModifyItemList) with the new totals of the touched items: the client sets each item by its
    /// ItemCfg type (currency, material, gift, props…) and leaves the rest alone. 17009 is the full material list
    /// (MaterialData.InitMaterialList wipes the bag first), so it is only valid at login: using it for a diff left the bag
    /// with just the touched items.
    /// </summary>
    public static async Task<List<GameResponse>> FramesAsync(GameAccountRepository accounts, ProtoCodec codec, GameRequest request,
        IEnumerable<long> itemIds, CancellationToken ct)
    {
        var ids = itemIds.Where(x => x > 0).ToHashSet();
        var frames = new List<GameResponse>();
        if (ids.Count == 0) return frames;
        var inv = (await accounts.GetInventoryAsync(request.AccountId, ct))
            .Where(x => ids.Contains(x.Id)).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        if (ids.Contains(12))
        {
            var profile = await accounts.GetProfileAsync(request.AccountId, ct);
            if (profile is not null)
            {
                var (_, totalExp) = Config.NormalizeUserProgress(profile.Level, profile.Experience);
                inv[12] = totalExp;
            }
        }
        // Items spent down to 0 may have no row any more: they are sent as 0 so the client clears them. Entities (heroes,
        // sigils, servants…) are not stackable items and have their own pushes below.
        var items = ids.Where(id => !SourceGameConfig.ClubItemIds.Contains(id)).Where(id => inv.ContainsKey(id) || SourceGameConfig.ValidCurrencyIds.Contains(id) || Config.ItemTypes.ContainsKey(id))
            .Order().Select(id => (object)new Dictionary<string, object?>
        {
            ["id"] = (uint)id, ["num"] = (uint)Math.Clamp(inv.GetValueOrDefault(id), 0, uint.MaxValue), ["time_valid"] = 0u
        }).ToArray();
        ushort srv = (ushort)(request.ServerIndex + 1);
        if (items.Length > 0)
            frames.Add(new GameResponse(17023, 0, srv, codec.Encode("sc_17023", new Dictionary<string, object?> { ["normal_items"] = items })));

        // Entity live sync: whenever any flow (gacha, mail, gift boxes, tasks, shop, stage drops) grants a hero, skin,
        // piece, weapon servant or sigil, push its authoritative record so the client unlocks/shows it immediately.
        var heroIds = ids.Where(ItemKinds.IsHero).ToHashSet();
        foreach (var skinId in ids.Where(ItemKinds.IsSkin))
            if (ItemKinds.HeroForSkin(skinId) is > 0 and var hid) heroIds.Add(hid);
        foreach (var heroId in heroIds.Order())
            if (await LoginBootstrap.BuildSingleHeroNetRecAsync(accounts, request.AccountId, heroId, ct) is { } heroRec)
                frames.Add(new GameResponse(14007, 0, srv, codec.Encode("sc_14007", new Dictionary<string, object?> { ["hero"] = heroRec })));

        var pieceHeroIds = ids.Where(ItemKinds.IsPiece).Select(id => id - 10000).ToHashSet();
        if (pieceHeroIds.Count > 0)
        {
            var pieceMap = (await accounts.GetHeroPiecesAsync(request.AccountId, ct)).ToDictionary(p => p.Hero, p => p.Num);
            foreach (var hid in pieceHeroIds) pieceMap.TryAdd(hid, 0);
            frames.Add(new GameResponse(14019, 0, srv, codec.Encode("sc_14019", new Dictionary<string, object?>
            {
                ["piece_list"] = pieceMap.OrderBy(kv => kv.Key)
                    .Select(kv => (object)new Dictionary<string, object?> { ["id"] = (uint)kv.Key, ["num"] = (uint)kv.Value }).ToArray()
            })));
        }

        if (ids.Any(ItemKinds.IsServant))
        {
            var servants = await accounts.GetServantRowsAsync(request.AccountId, ct);
            frames.Add(new GameResponse(46011, 0, srv, codec.Encode("sc_46011", new Dictionary<string, object?>
            {
                ["servant_list"] = servants.Select(s => (object)new Dictionary<string, object?>
                {
                    ["uid"] = (ulong)s.Uid, ["id"] = (uint)s.Prefab, ["stage"] = (uint)s.Stage, ["is_locked"] = s.Lock ? 1u : 0u
                }).ToArray()
            })));
        }

        if (ids.Any(ItemKinds.IsSigil))
        {
            var sigils = await accounts.GetSigilsAsync(request.AccountId, ct);
            frames.Add(new GameResponse(13009, 0, srv, codec.Encode("sc_13009", new Dictionary<string, object?>
            {
                ["equip_list"] = sigils.Select(SigilSystem.EquipRec).ToArray(),
                ["is_init"] = 0u
            })));
        }
        return frames;
    }

    public static object[] Rewards(IEnumerable<(long ItemId, long Count)> items) =>
        items.Select(x => (object)new Dictionary<string, object?> { ["item_id"] = (uint)x.ItemId, ["item_num"] = (uint)x.Count }).ToArray();

    /// <summary>Reply + preceding inventory refresh pushes.</summary>
    public static async Task<IReadOnlyList<GameResponse>> ReplyWithSyncAsync(GameAccountRepository accounts, ProtoCodec codec, GameRequest request,
        uint sc, Dictionary<string, object?> payload, IEnumerable<long> touched, CancellationToken ct)
    {
        var frames = await FramesAsync(accounts, codec, request, touched, ct);
        frames.Add(HandlerHelpers.Reply(codec, request, sc, payload));
        return frames;
    }

    public static IReadOnlyList<(long, long)> Pairs(System.Text.Json.JsonElement arr) =>
        arr.ValueKind != System.Text.Json.JsonValueKind.Array ? [] :
        arr.EnumerateArray().Where(p => p.ValueKind == System.Text.Json.JsonValueKind.Array && p.GetArrayLength() >= 2)
            .Select(p => (p[0].GetInt64(), p[1].GetInt64())).ToArray();
}

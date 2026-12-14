using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using HarmonyLib;
using RebirthClient.Common;
using UnityEngine;

namespace StageTourEnhanced
{
    /// Online co-op Tour: everyone uses their own Tour screens, and the choices that change the shared run
    /// (starting setup, next song, shop, moving on) become band votes. When everyone picks the same thing
    /// the leader's game does it straight away; if votes still differ 20 seconds after the first one,
    /// one of the votes cast is picked at random. The leader then sends the updated Tour to everyone.
    internal static class TourVote
    {
        public const float Timeout = 20f;

        private sealed class Vote
        {
            public string Key, Label, Name;
            public int Inst = -1;
        }

        private static readonly Dictionary<string, Vote> _ballot = new();
        private static float _firstVoteAt = -1f;
        private static float _agreedAt = -1f;
        private static bool _allow;
        private static float _graceUntil;   // leader: the game's own follow-up steps after a band choice
        private static bool Passing => _allow || Time.unscaledTime < _graceUntil;
        private static float _nextNotice;
        private static readonly System.Random _rng = new();

        /// Parts (lead guitar, drums...) each other player's band plays, so the Tour offers the same songs to everyone.
        public static readonly Dictionary<string, List<string>> PeerParts = new();
        public static readonly Dictionary<string, string> PeerNames = new();
        private static string _sentParts;
        private static int _sentPartsPeers = -1;
        private static float _nextParts;

        // Leader's screen, mirrored by members: "setup" while choosing a new Tour, otherwise "game".
        public static string HostPage = "game";
        private static string _sentPage;
        private static float _nextPage;
        private static float _sendTourAt = -1f;
        private static float _autoStartAt = -1f;

        public static void Init(Harmony harmony)
        {
            CoopNet.Received += OnMessage;
            var nt = typeof(RebirthClient.Campaign.NewTourMenu.NewTourMenu);
            var shop = typeof(RebirthClient.Campaign.ShopMenu.ShopMenu);
            var tl = typeof(RebirthClient.Campaign.TourTimeline.TourTimelineMenu);
            var song = typeof(RebirthClient.Campaign.TourTimeline.SongSelection.SongSelectionSubMenu);

            Patch(harmony, nt, "NextStep", nameof(StepPrefix));
            Patch(harmony, nt, "ConfirmTourStart", nameof(ConfirmPrefix));
            // Picking a song is the vote: the instrument list after it is skipped in co-op (instruments
            // were chosen in band setup).
            Patch(harmony, song, "ShowInstrumentList", nameof(SongPrefix), nameof(SongPostfix));
            Patch(harmony, shop, "Buy", nameof(BuyPrefix));
            Patch(harmony, shop, "Sell", nameof(SellPrefix));
            Patch(harmony, shop, "RestockShop", nameof(RerollPrefix));
            Patch(harmony, tl, "StartNextState", nameof(NextPrefix));
            Patch(harmony, typeof(RebirthClient.Campaign.LoungeMenu.LoungeMenu), "StartNextSong", nameof(NextPrefix));
            Patch(harmony, tl, "StartSong", nameof(StartPrefix));

            // The leader picks whether to continue the saved run or start a new one; members follow.
            Patch(harmony, typeof(RebirthClient.Campaign.OverviewMenu.OverviewMenu), "ContinueTour", nameof(LeaderOnlyPrefix));
            Patch(harmony, nt, "BeginConfigFlow", nameof(LeaderOnlyPrefix), nameof(BeginPostfix));
            Patch(harmony, nt, "CancelConfigFlow", nameof(LeaderOnlyPrefix), nameof(CancelPostfix));
            // Rearranging the band's items is the leader's job.
            Patch(harmony, shop, "MoveInspiration", nameof(LeaderOnlyPrefix));
        }

        private static void Patch(Harmony harmony, Type t, string name, string prefix, string postfix = null)
        {
            var m = AccessTools.Method(t, name);
            if (m == null) { Plugin.L.LogWarning($"TourVote: {t.Name}.{name} missing"); return; }
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(TourVote), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(TourVote), postfix));
        }

        // who's voting

        public static bool Online
        {
            get
            {
                try
                {
                    var s = GlobalVariables.Social;
                    return TourSync.Enabled.Value && s != null && s.IsInRoom && CoopNet.Peers.Count > 0;
                }
                catch { return false; }
            }
        }

        public static bool IsLeader
        {
            get { try { return GlobalVariables.Social?.IsHost == true; } catch { return false; } }
        }

        private static string Me => CoopNet.MyAccount();

        private static List<string> Voters()
        {
            var list = new List<string> { Me };
            list.AddRange(CoopNet.Peers.Keys);
            return list;
        }

        public static string LocalName()
        {
            try
            {
                foreach (var p in GlobalVariables.Players?._players ?? new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<RebirthClient.Common.Players.Player>(0))
                {
                    if (p == null || p.TryCast<RebirthClient.Common.Players.LocalPlayer>() == null) continue;
                    var n = p._Profile_k__BackingField?._Name_k__BackingField;
                    if (!string.IsNullOrEmpty(n)) return n;
                }
            }
            catch { }
            return "You";
        }

        private static int LocalInstrument()
        {
            try
            {
                foreach (var p in GlobalVariables.Players?._players ?? new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<RebirthClient.Common.Players.Player>(0))
                {
                    if (p == null || p.TryCast<RebirthClient.Common.Players.LocalPlayer>() == null) continue;
                    var prof = p._Profile_k__BackingField;
                    if (prof != null) return (int)prof._Instrument_k__BackingField;
                }
            }
            catch { }
            return -1;
        }

        // casting votes

        private static bool Cast(string key, string label, int inst = -1)
        {
            if (Passing || !Online) return true;
            var v = new Vote { Key = key, Label = label, Name = LocalName(), Inst = inst };
            Record(Me, v);
            CoopNet.Send("vote", new JsonObject { ["key"] = key, ["label"] = label, ["name"] = v.Name, ["inst"] = inst });
            VoteHud.Toast($"You voted: {label}");
            return false;
        }

        private static void Record(string acct, Vote v)
        {
            if (_ballot.Count == 0) _firstVoteAt = Time.unscaledTime;
            _ballot[acct] = v;
            _agreedAt = -1f;
            if (!string.IsNullOrEmpty(v.Name)) PeerNames[acct] = v.Name;
        }

        private static void Clear()
        {
            _agreedAt = -1f;
            _ballot.Clear();
            _firstVoteAt = -1f;
        }

        private static bool LeaderOnlyPrefix()
        {
            if (_allow || MemberTourUi.Allowing || !Online || IsLeader) return true;
            if (Time.unscaledTime >= _nextNotice)
            {
                _nextNotice = Time.unscaledTime + 3f;
                VoteHud.Toast("The party leader picks this one");
            }
            return false;
        }

        private static void BeginPostfix()
        {
            if (Online && IsLeader) { HostPage = "setup"; Clear(); }
        }

        private static void CancelPostfix()
        {
            if (Online && IsLeader && HostPage == "setup") { HostPage = "game"; Clear(); }
        }

        // New Tour setup goes in stages: everyone picks their own difficulty, then the band votes on the
        // starting aura, then the Tour size, then starting. Nobody moves on until the vote is settled.
        private static bool StepPrefix(RebirthClient.Campaign.NewTourMenu.NewTourMenu __instance, RebirthClient.Campaign.NewTourMenu.TourSetupStep calledFromStep)
        {
            if (Passing || !Online) return true;
            try
            {
                var p = __instance.CurrentTourParameters;
                switch (calledFromStep)
                {
                    case RebirthClient.Campaign.NewTourMenu.TourSetupStep.StartingInspiration:
                    {
                        var insp = p.StartingInspiration;
                        return Cast("aura|" + (insp?.Id ?? ""), "Aura: " + (insp == null ? "none" : Safe(() => insp.ToLocalizedName(), insp.Id)));
                    }
                    case RebirthClient.Campaign.NewTourMenu.TourSetupStep.TourSize:
                    {
                        var level = p.InspirationLevel;
                        return Cast("size|" + (level?.name ?? ""), "Tour size: " + Pretty(Safe(() => level?._name, level?.name) ?? "?"));
                    }
                    default:
                        return true; // difficulty is each player's own
                }
            }
            catch (Exception e) { CoopNet.Log("vote step: " + e.Message); return true; }
        }

        private static bool ConfirmPrefix() => Cast("confirm", "Start the Tour");

        private static bool SongPrefix(RebirthClient.Campaign.TourTimeline.SongSelection.SongSelectionSubMenu __instance, RebirthCommon.Song.SongEntry song)
        {
            if (Passing || !Online || song == null) return true;
            try { return Cast("song|" + song.Id, SongTitle(song), LocalInstrument()); }
            catch (Exception e) { CoopNet.Log("vote song: " + e.Message); return true; }
        }

        // Local co-op (no online party): skip the instrument list too and use the band setup's instrument.
        private static void SongPostfix(RebirthClient.Campaign.TourTimeline.SongSelection.SongSelectionSubMenu __instance, RebirthCommon.Song.SongEntry song)
        {
            if (_allow || Online || song == null || BandSetup.LocalPlayerCount() < 2) return;
            int inst = LocalInstrument();
            if (inst < 0) return;
            _allow = true;
            try { __instance.OnInstrumentClicked((RebirthCommon.Info.Instrument)inst); }
            catch (Exception e) { CoopNet.Log("co-op song pick: " + e.Message); }
            finally { _allow = false; }
        }

        private static string Pretty(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0 && char.IsUpper(s[i]) && char.IsLower(s[i - 1])) sb.Append(' ');
                sb.Append(s[i]);
            }
            return sb.ToString();
        }

        private static bool BuyPrefix(RebirthClient.Common.Campaign.ShopContainer shop, RebirthClient.Common.Campaign.ShopContainer.Entry shopEntry)
        {
            if (_allow || !Online) return true;
            try
            {
                var tour = GlobalVariables.Tour;
                string which = tour != null && tour.ConsumableShop != null && shop.Pointer == tour.ConsumableShop.Pointer ? "C" : "I";
                int idx = IndexOf(shop._entries, shopEntry);
                var def = shopEntry.Actor;
                return Cast($"buy|{which}|{idx}|{def?.Id}", $"Buy {Safe(() => def.ToLocalizedName(), def?.Id)} ({shopEntry.Cost})");
            }
            catch (Exception e) { CoopNet.Log("vote buy: " + e.Message); return true; }
        }

        private static bool SellPrefix(RebirthCommon.Engine.ItemActor actor, RebirthClient.Common.Campaign.Definitions.ItemActorDefinition actorDefinition)
        {
            if (_allow || !Online) return true;
            try
            {
                var tour = GlobalVariables.Tour;
                bool consumable = actor.TryCast<RebirthCommon.Engine.Consumable>() != null;
                int idx = consumable ? IndexOf(tour?.Consumables, actor) : IndexOf(tour?.Inspirations, actor);
                return Cast($"sell|{(consumable ? "C" : "I")}|{idx}|{actorDefinition?.Id}", $"Sell {Safe(() => actorDefinition.ToLocalizedName(), actorDefinition?.Id)}");
            }
            catch (Exception e) { CoopNet.Log("vote sell: " + e.Message); return true; }
        }

        private static bool RerollPrefix() => Cast("reroll", "Reroll the shop");
        private static bool NextPrefix() => Cast("next", "Move on");
        private static bool StartPrefix() => Cast("start", "Start the song");

        // messages

        private static void OnMessage(string kind, JsonObject payload)
        {
            var from = payload?["acct"]?.ToString() ?? "?";
            switch (kind)
            {
                case "vote":
                    var v = new Vote
                    {
                        Key = payload["key"]?.ToString() ?? "",
                        Label = payload["label"]?.ToString() ?? "?",
                        Name = payload["name"]?.ToString() ?? "Player",
                        Inst = payload["inst"]?.GetValue<int>() ?? -1,
                    };
                    Record(from, v);
                    VoteHud.Toast($"{v.Name} voted: {v.Label}");
                    break;
                case "vote.done":
                    Clear();
                    var label = payload["label"]?.ToString() ?? "";
                    bool ok = payload["ok"]?.GetValue<bool>() != false;
                    VoteHud.Toast(ok ? $"Band chose: {label}" : $"Couldn't do \"{label}\" on the leader's side");
                    var doneKey = payload["key"]?.ToString() ?? "";
                    if (ok && (doneKey.StartsWith("aura|") || doneKey.StartsWith("size|")))
                    {
                        _allow = true;
                        try { ApplyStep(doneKey); } catch (Exception e) { CoopNet.Log("vote: couldn't follow the setup step: " + e.Message); }
                        finally { _allow = false; }
                    }
                    if (doneKey == "confirm") MemberTourUi.SetupDecided();
                    break;
                case "vote.notice":
                    VoteHud.Toast(payload["text"]?.ToString() ?? "");
                    break;
                case "band.parts":
                    var list = new List<string>();
                    if (payload["parts"] is JsonArray arr) foreach (var n in arr) { var s = n?.ToString(); if (!string.IsNullOrEmpty(s)) list.Add(s); }
                    PeerParts[from] = list;
                    var name = payload["name"]?.ToString();
                    if (!string.IsNullOrEmpty(name)) PeerNames[from] = name;
                    break;
                case "hello":
                    _sentParts = null; // a new player: tell them what we play
                    break;
            }
        }

        // leader

        public static void Tick()
        {
            if (!Online)
            {
                if (_ballot.Count > 0) Clear();
                HostPage = "game";
                _sentPage = null;
                PeerParts.Clear();
                return;
            }
            SendPartsIfChanged();
            if (!IsLeader) return;

            SendPageIfChanged();
            if (_sendTourAt > 0 && Time.unscaledTime >= _sendTourAt)
            {
                _sendTourAt = -1f;
                OnlineTour.SendTourNow("vote", force: true);
            }
            if (_autoStartAt > 0 && Time.unscaledTime >= _autoStartAt)
            {
                _autoStartAt = -1f;
                if (_ballot.Count == 0 && !GameScene.InSong)
                {
                    var tl = Find<RebirthClient.Campaign.TourTimeline.TourTimelineMenu>();
                    _allow = true;
                    try { tl?.StartSong(); CoopNet.Log("vote: starting the band's song"); }
                    catch (Exception e) { CoopNet.Log("vote: couldn't start the song: " + e.Message); }
                    finally { _allow = false; }
                }
            }
            if (_ballot.Count == 0) return;
            _autoStartAt = -1f; // someone's voting on something else first

            var voters = Voters();
            foreach (var gone in _ballot.Keys.Where(k => !voters.Contains(k)).ToList()) _ballot.Remove(gone);
            if (_ballot.Count == 0) { Clear(); return; }

            bool everyone = voters.All(_ballot.ContainsKey);
            bool same = _ballot.Values.Select(x => x.Key).Distinct().Count() == 1;
            if (everyone && same)
            {
                // Show "everyone picked X" for a moment so it's clear the band agreed, then do it.
                if (_agreedAt < 0) _agreedAt = Time.unscaledTime;
                if (Time.unscaledTime - _agreedAt >= 1.5f) Decide(_ballot.Values.First(), "everyone agreed");
                return;
            }
            if (Time.unscaledTime - _firstVoteAt >= Timeout)
            {
                var votes = _ballot.Values.ToList();
                var pick = votes[_rng.Next(votes.Count)];
                Decide(pick, same ? "time's up" : "time's up, picked at random");
            }
        }

        public static float SecondsLeft => _firstVoteAt < 0 ? 0 : Mathf.Max(0, Timeout - (Time.unscaledTime - _firstVoteAt));

        private static void Decide(Vote v, string why)
        {
            Vote mine = null;
            _ballot.TryGetValue(Me, out mine);
            Clear();
            bool ok;
            _allow = true;
            try { ok = Execute(v, mine); }
            catch (Exception e) { CoopNet.Log($"vote: doing '{v.Label}' failed: {e}"); ok = false; }
            finally { _allow = false; }
            CoopNet.Log($"vote: band chose '{v.Label}' ({why}){(ok ? "" : " - couldn't do it here")}");
            CoopNet.Send("vote.done", new JsonObject { ["key"] = v.Key, ["label"] = v.Label, ["ok"] = ok });
            VoteHud.Toast(ok ? $"Band chose: {v.Label}" : $"Couldn't do \"{v.Label}\" (open that screen and vote again)");
            if (ok) _sendTourAt = Time.unscaledTime + 0.4f;
            if (ok && v.Key.StartsWith("song|"))
            {
                // Picking the song is the vote; give everyone a moment to see the goals, then play.
                _autoStartAt = Time.unscaledTime + 5f;
                VoteHud.Toast($"Band chose: {v.Label} - starting in 5s");
                CoopNet.Send("vote.notice", new JsonObject { ["text"] = $"Band chose: {v.Label} - starting in 5s" });
            }
        }

        private static T Find<T>() where T : Component
        {
            var active = UnityEngine.Object.FindObjectOfType<T>();
            if (active != null) return active;
            foreach (var o in Resources.FindObjectsOfTypeAll<T>())
                if (o != null && o.gameObject.scene.IsValid()) return o;
            return null;
        }

        private static bool Execute(Vote v, Vote mine)
        {
            var parts = v.Key.Split('|');
            var tour = GlobalVariables.Tour;
            switch (parts[0])
            {
                case "aura":
                case "size":
                    return ApplyStep(v.Key);
                case "confirm":
                {
                    var nt = Find<RebirthClient.Campaign.NewTourMenu.NewTourMenu>();
                    if (nt == null) return false;
                    nt.ConfirmTourStart();
                    HostPage = "game";
                    _graceUntil = Time.unscaledTime + 3f;
                    return true;
                }
                case "song":
                {
                    var sub = Find<RebirthClient.Campaign.TourTimeline.SongSelection.SongSelectionSubMenu>();
                    if (sub == null || sub._offeredSongs == null) return false;
                    RebirthCommon.Song.SongEntry entry = null;
                    for (int i = 0; i < sub._offeredSongs.Count; i++)
                        if (sub._offeredSongs[i]?.Id == parts[1]) { entry = sub._offeredSongs[i]; break; }
                    if (entry == null) { CoopNet.Log("vote: that song isn't on the leader's list"); return false; }
                    int inst = LocalInstrument();
                    if (inst < 0) inst = mine?.Inst ?? v.Inst;
                    // The game moves on by itself after the pick; let those steps through instead of voting on them.
                    _graceUntil = Time.unscaledTime + 3f;
                    sub.ShowInstrumentList(entry);
                    sub.OnInstrumentClicked((RebirthCommon.Info.Instrument)inst);
                    return true;
                }
                case "buy":
                {
                    if (tour == null) return false;
                    var shop = parts[1] == "C" ? tour.ConsumableShop : tour.InspirationShop;
                    var entries = shop?._entries;
                    if (entries == null) return false;
                    RebirthClient.Common.Campaign.ShopContainer.Entry entry = null;
                    if (int.TryParse(parts[2], out var idx) && idx >= 0 && idx < entries.Count && entries[idx]?.Actor?.Id == parts[3]) entry = entries[idx];
                    for (int i = 0; entry == null && i < entries.Count; i++) if (entries[i]?.Actor?.Id == parts[3]) entry = entries[i];
                    var menu = Find<RebirthClient.Campaign.ShopMenu.ShopMenu>();
                    if (entry == null || menu == null) return false;
                    menu.Buy(shop, entry);
                    return true;
                }
                case "sell":
                {
                    if (tour == null) return false;
                    var menu = Find<RebirthClient.Campaign.ShopMenu.ShopMenu>();
                    if (menu == null) return false;
                    RebirthCommon.Engine.ItemActor actor = null;
                    RebirthClient.Common.Campaign.Definitions.ItemActorDefinition def = null;
                    var cfg = Resources.FindObjectsOfTypeAll<RebirthClient.Common.Campaign.Definitions.CampaignDefinitionsConfig>().FirstOrDefault();
                    int.TryParse(parts[2], out var idx);
                    if (parts[1] == "C")
                    {
                        var list = tour.Consumables;
                        actor = PickActor(list, idx, parts[3]);
                        if (cfg?._consumablesById != null && cfg._consumablesById.ContainsKey(parts[3])) def = cfg._consumablesById[parts[3]];
                    }
                    else
                    {
                        var list = tour.Inspirations;
                        actor = PickActor(list, idx, parts[3]);
                        if (cfg?._inspirationsById != null && cfg._inspirationsById.ContainsKey(parts[3])) def = cfg._inspirationsById[parts[3]];
                    }
                    if (actor == null || def == null) return false;
                    menu.Sell(actor, def);
                    return true;
                }
                case "reroll":
                {
                    var menu = Find<RebirthClient.Campaign.ShopMenu.ShopMenu>();
                    if (menu == null) return false;
                    menu.RestockShop();
                    return true;
                }
                case "next":
                {
                    var lounge = UnityEngine.Object.FindObjectOfType<RebirthClient.Campaign.LoungeMenu.LoungeMenu>();
                    if (lounge != null && lounge.isActiveAndEnabled) { lounge.StartNextSong(); return true; }
                    var tl = Find<RebirthClient.Campaign.TourTimeline.TourTimelineMenu>();
                    if (tl == null) return false;
                    tl.StartNextState();
                    return true;
                }
                case "start":
                {
                    var tl = Find<RebirthClient.Campaign.TourTimeline.TourTimelineMenu>();
                    if (tl == null) return false;
                    tl.StartSong();
                    return true;
                }
            }
            return false;
        }

        /// Everyone's game takes the band's aura / Tour size and moves to the next setup step together.
        private static bool ApplyStep(string key)
        {
            var parts = key.Split('|');
            var nt = Find<RebirthClient.Campaign.NewTourMenu.NewTourMenu>();
            if (nt == null) return false;
            var cfg = Resources.FindObjectsOfTypeAll<RebirthClient.Common.Campaign.Definitions.CampaignDefinitionsConfig>().FirstOrDefault();
            var p = nt.CurrentTourParameters;
            RebirthClient.Campaign.NewTourMenu.TourSetupStep step;
            if (parts[0] == "aura")
            {
                step = RebirthClient.Campaign.NewTourMenu.TourSetupStep.StartingInspiration;
                if (cfg?._inspirationsById != null && parts.Length > 1 && cfg._inspirationsById.ContainsKey(parts[1]))
                    p.StartingInspiration = cfg._inspirationsById[parts[1]];
            }
            else
            {
                step = RebirthClient.Campaign.NewTourMenu.TourSetupStep.TourSize;
                if (cfg?._inspirationLevels != null && parts.Length > 1)
                    foreach (var lvl in cfg._inspirationLevels)
                        if (lvl != null && lvl.name == parts[1]) { p.InspirationLevel = lvl; break; }
            }
            nt.CurrentTourParameters = p;
            nt.NextStep(step);
            return true;
        }

        private static RebirthCommon.Engine.ItemActor PickActor<T>(Il2CppSystem.Collections.Generic.List<T> list, int idx, string id) where T : RebirthCommon.Engine.ItemActor
        {
            if (list == null) return null;
            if (idx >= 0 && idx < list.Count && list[idx] != null) return list[idx];
            for (int i = 0; i < list.Count; i++) if (list[i] != null) return list[i];
            return null;
        }

        private static int IndexOf<T>(Il2CppSystem.Collections.Generic.List<T> list, Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase item) where T : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase
        {
            if (list == null || item == null) return -1;
            for (int i = 0; i < list.Count; i++) if (list[i] != null && list[i].Pointer == item.Pointer) return i;
            return -1;
        }

        public static string SongTitle(RebirthCommon.Song.SongEntry e)
        {
            try
            {
                var name = e._song?.Name.Original;
                var artist = e._song?.Artist;
                string a = artist != null && artist.Length > 0 ? artist[0].Original : null;
                if (!string.IsNullOrEmpty(name)) return string.IsNullOrEmpty(a) ? name : $"{name} ({a})";
            }
            catch { }
            return e?.Id ?? "?";
        }

        private static string Safe(Func<string> f, string fallback)
        {
            try { var s = f(); return string.IsNullOrEmpty(s) ? fallback : s; } catch { return fallback; }
        }

        private static void SendPartsIfChanged()
        {
            if (Time.unscaledTime < _nextParts) return;
            _nextParts = Time.unscaledTime + 2f;
            var parts = TourSongFilter.LocalParts();
            var s = string.Join(",", parts);
            if (s == _sentParts && CoopNet.Peers.Count == _sentPartsPeers) return;
            _sentParts = s;
            _sentPartsPeers = CoopNet.Peers.Count;
            var arr = new JsonArray();
            foreach (var p in parts) arr.Add(p);
            CoopNet.Send("band.parts", new JsonObject { ["parts"] = arr, ["name"] = LocalName() });
        }

        private static float _nextWhere;

        private static void SendPageIfChanged()
        {
            if (Time.unscaledTime < _nextWhere) return;
            _nextWhere = Time.unscaledTime + 0.5f;
            var where = OnlineTour.Where();
            var page = $"{where}|{HostPage}";
            if (page == _sentPage && Time.unscaledTime < _nextPage) return;
            _nextPage = Time.unscaledTime + 3f;
            _sentPage = page;
            CoopNet.Send("tour.page", new JsonObject
            {
                ["where"] = where,
                ["page"] = HostPage,
                ["type"] = GlobalVariables.Campaign?.Type.ToString() ?? "",
            });
        }

        // what the overlay shows

        public static string Describe()
        {
            if (!Online || _ballot.Count == 0) return null;
            var sb = new System.Text.StringBuilder();
            sb.Append($"<b>BAND VOTE</b>   <color=#FFD24A>{Mathf.CeilToInt(SecondsLeft)}s</color>\n");
            foreach (var g in _ballot.GroupBy(kv => kv.Value.Key))
            {
                var names = string.Join(", ", g.Select(kv => NameOf(kv.Key)));
                sb.Append($"{g.First().Value.Label}  <color=#7FD8FF>< {names}</color>\n");
            }
            var waiting = Voters().Where(a2 => !_ballot.ContainsKey(a2)).Select(NameOf).ToList();
            if (waiting.Count > 0) sb.Append($"<color=#999999>Waiting for {string.Join(", ", waiting)}</color>\n");
            else if (_ballot.Values.Select(x => x.Key).Distinct().Count() == 1) sb.Append("<color=#7CFC7C><b>Everyone agreed!</b></color>\n");
            else sb.Append("<color=#FFB060>Votes differ: change yours, or one is picked at random when time's up</color>\n");
            return sb.ToString().TrimEnd();
        }

        private static string NameOf(string acct) => acct == Me ? LocalName() : PeerNames.TryGetValue(acct, out var n) ? n : "Player";

        // Show who voted for what right on the options: song list, aura list, Tour size buttons.
        private static readonly Dictionary<IntPtr, string> _original = new();

        private static void Tag(TMPro.TMP_Text text, string key)
        {
            if (text == null) return;
            const string mark = "  <color=#7CD8FF><";
            var current = text.text ?? "";
            if (!_original.TryGetValue(text.Pointer, out var original) || (current != original && !current.StartsWith(original + mark)))
            {
                int cut = current.IndexOf(mark, StringComparison.Ordinal);
                original = cut >= 0 ? current.Substring(0, cut) : current;
                _original[text.Pointer] = original;
            }
            var who = Online ? _ballot.Where(kv => kv.Value.Key == key).Select(kv => NameOf(kv.Key)).ToList() : new List<string>();
            var want = who.Count == 0 ? original : $"{original}{mark} {string.Join(", ", who)}</color>";
            if (current != want) text.text = want;
        }

        public static void DecorateAll()
        {
            if (!Online) { if (_original.Count > 0) _original.Clear(); return; }
            try
            {
                var sub = UnityEngine.Object.FindObjectOfType<RebirthClient.Campaign.TourTimeline.SongSelection.SongSelectionSubMenu>();
                if (sub != null && sub._buttonsContainer != null && sub._offeredSongs != null)
                {
                    var buttons = sub._buttonsContainer.GetComponentsInChildren<RebirthClient.Campaign.TourTimeline.SongSelection.SongSelectionButtonItem>();
                    if (buttons != null && buttons.Length == sub._offeredSongs.Count)
                        for (int i = 0; i < buttons.Length; i++) Tag(buttons[i]?._songName, "song|" + sub._offeredSongs[i]?.Id);
                }
            }
            catch { }
            try
            {
                var aura = UnityEngine.Object.FindObjectOfType<RebirthClient.Campaign.NewTourMenu.StartingInspirationStep>();
                if (aura != null && aura._actorListContainer != null)
                    foreach (var row in aura._actorListContainer.GetComponentsInChildren<RebirthClient.Campaign.Common.ActorRow>())
                        if (row?._inspirationDefinition != null) Tag(row._actorNameText, "aura|" + row._inspirationDefinition.Id);
            }
            catch { }
            try
            {
                var size = UnityEngine.Object.FindObjectOfType<RebirthClient.Campaign.NewTourMenu.TourSizeStep>();
                var levels = size?._inspirationLevels;
                if (size != null && levels != null)
                {
                    var buttons = new[] { size._debutButton, size._skilledButton, size._professionalButton, size._legendButton };
                    for (int i = 0; i < buttons.Length && i < levels.Length; i++)
                        if (buttons[i] != null && levels[i] != null) Tag(buttons[i].GetComponentInChildren<TMPro.TMP_Text>(), "size|" + levels[i].name);
                }
            }
            catch { }
        }
    }

    /// Small on-screen panel for band votes and short notices.
    internal static class VoteHud
    {
        private static GameObject _root;
        private static TMPro.TextMeshProUGUI _text;
        private static UnityEngine.UI.Image _bg;
        private static string _toast;
        private static float _toastUntil;
        private static float _next;

        public static void Toast(string s)
        {
            _toast = s;
            _toastUntil = Time.unscaledTime + 4f;
            _next = 0;
        }

        public static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.2f;
            if (GameScene.InSong)
            {
                // Don't hold on to menu fonts/materials while scenes load and unload around a song.
                if (_root != null) { UnityEngine.Object.Destroy(_root); }
                _root = null; _text = null; _bg = null;
                return;
            }
            TourVote.DecorateAll();
            try
            {
                string body = GameScene.InSong ? null : TourVote.Describe();
                string toast = Time.unscaledTime < _toastUntil && !GameScene.InSong ? _toast : null;
                string text = body == null ? toast : toast == null ? body : body + "\n<size=80%><color=#BBBBBB>" + toast + "</color></size>";
                if (string.IsNullOrEmpty(text))
                {
                    if (_root != null && _root.activeSelf) _root.SetActive(false);
                    return;
                }
                if (!Ensure()) return;
                if (!_root.activeSelf) _root.SetActive(true);
                _text.text = text;
                int lines = text.Count(c => c == '\n') + 1;
                _bg.rectTransform.sizeDelta = new Vector2(760, 24 + lines * 34);
            }
            catch (Exception e) { CoopNet.Log("vote hud: " + e.Message); _next = Time.unscaledTime + 5f; }
        }

        private static bool Ensure()
        {
            if (_root != null && _text != null && _bg != null) return true;
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            TMPro.TMP_FontAsset font = null;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<TMPro.TextMeshProUGUI>())
                if (t != null && t.font != null) { font = t.font; break; }
            if (font == null) return false;

            _root = new GameObject("STE Band Vote");
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;
            var scaler = _root.AddComponent<UnityEngine.UI.CanvasScaler>();
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 1f;

            var panel = new GameObject("Panel");
            panel.transform.SetParent(_root.transform, false);
            _bg = panel.AddComponent<UnityEngine.UI.Image>();
            _bg.color = new Color(0f, 0f, 0f, 0.78f);
            _bg.raycastTarget = false;
            var rt = _bg.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0, -16);
            rt.sizeDelta = new Vector2(760, 60);

            var label = new GameObject("Text");
            label.transform.SetParent(panel.transform, false);
            _text = label.AddComponent<TMPro.TextMeshProUGUI>();
            _text.font = font;
            _text.fontSize = 28;
            _text.color = Color.white;
            _text.alignment = TMPro.TextAlignmentOptions.Center;
            _text.raycastTarget = false;
            _text.richText = true;
            var trt = _text.rectTransform;
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(16, 8);
            trt.offsetMax = new Vector2(-16, -8);
            return true;
        }
    }
}

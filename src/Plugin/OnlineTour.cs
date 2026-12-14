using System;
using System.Linq;
using System.Text.Json.Nodes;
using HarmonyLib;
using RebirthClient.Common;
using RebirthClient.Gameplay;
using UnityEngine;

namespace StageTourEnhanced
{
    /// Online co-op Tour, step 2: the party leader plays the Tour; when a Tour song starts, the leader
    /// sends the current Tour (shared shop, goals, gig) to every modded member and switches the online
    /// room to that song in Tour mode. The game then loads the same song on every member's PC, the same
    /// way online Quickplay does. When the leader is back on the Tour screens, the room goes back to the
    /// menu so members wait there for the next song.
    internal static class OnlineTour
    {
        private static bool _songActive;
        private static float _noGameplaySince = -1f;
        private static float _next;

        public static void Init(Harmony harmony)
        {
            var awake = AccessTools.Method(typeof(GameplayManager), "Awake");
            if (awake != null) harmony.Patch(awake, postfix: new HarmonyMethod(typeof(OnlineTour), nameof(AwakePostfix)));
            CoopNet.Received += OnMessage;
        }

        private static bool InRoom() => GlobalVariables.Social?.IsInRoom == true;
        private static bool IsHost() => GlobalVariables.Social?.IsHost == true;

        // leader

        private static void AwakePostfix(GameplayManager __instance)
        {
            try
            {
                if (!TourSync.Enabled.Value || !InRoom() || !IsHost()) return;
                if (__instance.GameplayType != RebirthCommon.Info.GameplayType.Campaign) return;
                int others = 0;
                try { others = Math.Max(0, (GlobalVariables.Social._usersInRoom?.Count ?? 1) - 1); } catch { }
                if (CoopNet.Peers.Count == 0 && others == 0)
                {
                    CoopNet.Log("online tour: nobody else in the party, playing this Tour song alone");
                    return;
                }
                if (CoopNet.Peers.Count == 0)
                    CoopNet.Log($"online tour: {others} other player(s) in the party but no reply from their mod yet; starting the song for them anyway");

                SendTourNow("song", force: true);
                ExtendSyncTimeout();
                var p = __instance._gameplayParameters;
                var social = GlobalVariables.Social;
                // Wait (briefly) for members to confirm they've loaded this Tour before pulling them in.
                // Put this song (and Tour mode) on the party's room first: members read the song
                // the moment the room switches to "playing", so it has to be there already.
                social.SetGameplayTypeAndMode(p);
                social.SetSelectedSong(p);
                try { _songId = p.Song?.Id ?? ""; } catch { _songId = ""; }
                _pendingParams = p;
                _songSetAt = Time.unscaledTime;
                _switchDeadline = Time.unscaledTime + 8f;
                // The game's own song start (HostStartSong) runs ~2s later and refuses unless the room is already
                // in Gameplay. The server round trip may not be back by then, so record the state locally now;
                // the game does the same once the server confirms.
                social._RoomState_k__BackingField = RebirthApiClient.Core.Room.EGameRoomState.Gameplay;
                _songActive = true;
                _noGameplaySince = -1f;
                string song = "";
                try { song = p.Song?.Id ?? ""; } catch { }
                CoopNet.Log($"online tour: started Tour song '{song}' for the party ({CoopNet.Peers.Count} modded member(s))");
                Plugin.L.LogInfo($"Co-op Tour (online): sending the party into '{song}'.");
            }
            catch (Exception e) { CoopNet.Log("online tour start failed: " + e); }
        }

        private static RebirthClient.Common.Loading.GameplayParameters _pendingParams;
        private static float _switchDeadline;
        private static string _lastHash = "";
        private static float _nextLiveSend;

        private static bool _extended;

        // The game gives party members about 10s to load a song before starting without them. Custom songs
        // (and a Tour to load first) can take longer on slower PCs, so give Tour songs more time.
        private static void ExtendSyncTimeout()
        {
            if (_extended) return;
            try
            {
                var before = RebirthClient.Common.Players.Network.SocialManager.SyncHandshakeTimeout;
                var attempts = RebirthClient.Common.Players.Network.SocialManager.SyncHandshakeMaxAttempts;
                RebirthClient.Common.Players.Network.SocialManager.SyncHandshakeTimeout = Il2CppSystem.TimeSpan.FromSeconds(Math.Max(before.TotalSeconds, 30));
                RebirthClient.Common.Players.Network.SocialManager.SyncHandshakeMaxAttempts = Math.Max(attempts, attempts * 3);
                _extended = true;
                CoopNet.Log($"online tour: party load wait raised from {before.TotalSeconds:0}s/{attempts} tries to 30s/{attempts * 3} tries");
            }
            catch (Exception e) { CoopNet.Log("online tour: couldn't raise the party load wait: " + e.Message); }
        }

        private static string _songId = "";
        private static float _songSetAt;

        private static bool RoomHasSong()
        {
            try { return CoopNet.Room != null && CoopNet.Room.GetSongSelected()?.ToString() == _songId; } catch { return false; }
        }

        private static bool ReadyToSwitch()
        {
            if (Time.unscaledTime >= _switchDeadline) return true;
            if (Time.unscaledTime < _songSetAt + 0.5f) return false;
            return RoomHasSong() && (CoopNet.Peers.Count == 0 || AllAcked());
        }

        private static void SwitchNow()
        {
            var p = _pendingParams;
            _pendingParams = null;
            if (p == null) return;
            GlobalVariables.Social?.SetRoomStateToGameplay(p);
            CoopNet.Log((AllAcked() ? "online tour: everyone has the Tour" : "online tour: not everyone confirmed the Tour in time") +
                        (RoomHasSong() ? $", room song is {_songId}" : $", room song not confirmed yet ({_songId})") + "; starting the song for the party");
        }

        private static string LiveTourJson()
        {
            var container = GlobalVariables.Campaign?._tourContainer;
            if (container == null || container._Tour_k__BackingField == null) return null;
            var ms = new Il2CppSystem.IO.MemoryStream();
            container.Save(ms);
            byte[] bytes = ms.ToArray();
            var json = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            return json.TrimStart().StartsWith("{") ? json : null;
        }

        /// Which screen the leader is on: the Tour menus, a song, or elsewhere.
        public static string Where()
        {
            try
            {
                if (GameScene.InSong) return "song";
                if (UnityEngine.Object.FindObjectOfType<RebirthClient.Campaign.CampaignMenuManager>() != null) return "tour";
            }
            catch { }
            return "menu";
        }

        private static string Hash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in s) { h ^= c; h *= 16777619; }
                return h.ToString("x8");
            }
        }

        /// Serialises the live Tour straight from memory (it may not be saved to disk yet) and sends it.
        private static RebirthClient.Common.Campaign.TourGameState _overLogged;

        public static bool SendTourNow(string reason, bool force = false)
        {
            try
            {
                // Only save the Tour while it's settled: in the Tour screens (or right as a song is being set up),
                // never while scenes are loading after a song, and never once the run has been won or lost.
                var tour = GlobalVariables.Campaign?._tourContainer?._Tour_k__BackingField;
                if (tour == null) return false;
                var state = tour._GameState_k__BackingField;
                if (state == RebirthClient.Common.Campaign.TourGameState.Win || state == RebirthClient.Common.Campaign.TourGameState.Fail)
                {
                    if (_overLogged != state) { _overLogged = state; CoopNet.Log($"online tour: Tour is over ({state}), not sending it"); }
                    return false;
                }
                _overLogged = 0;
                if (reason != "song" && UnityEngine.Object.FindObjectOfType<RebirthClient.Campaign.CampaignMenuManager>() == null) return false;
                var json = LiveTourJson();
                if (json == null) return false;
                var where = Where();
                var h = Hash(json + "|" + where);
                if (!force && h == _lastHash) return true;
                _lastHash = h;
                var payload = new JsonObject
                {
                    ["type"] = GlobalVariables.Campaign?.Type.ToString() ?? "",
                    ["tour"] = json,
                    ["now"] = true,
                    ["reason"] = reason,
                    ["h"] = h,
                    ["where"] = where,
                };
                CoopNet.Send("tour.state", payload);
                CoopNet.Log($"online tour: sent live Tour ({json.Length} bytes, {reason})");
                return true;
            }
            catch (Exception e) { CoopNet.Log("online tour: couldn't send live Tour: " + e.Message); return false; }
        }

        public static void Tick()
        {
            if (_pendingParams != null && ReadyToSwitch())
            {
                try { SwitchNow(); } catch (Exception e) { CoopNet.Log("online tour switch failed: " + e.Message); _pendingParams = null; }
            }
            // Leader: keep members' copy of the Tour current while in the Tour menus, so it's loaded before any song.
            if (Time.unscaledTime >= _nextLiveSend)
            {
                _nextLiveSend = Time.unscaledTime + 2f;
                try
                {
                    if (TourSync.Enabled.Value && InRoom() && IsHost() && CoopNet.Peers.Count > 0 && !GameScene.InSong)
                        SendTourNow("update");
                }
                catch { }
            }
            if (!_songActive || Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            try
            {
                if (!InRoom() || !IsHost()) { _songActive = false; return; }
                bool playing = GameScene.InSong;
                if (playing) { _noGameplaySince = -1f; return; }
                if (_noGameplaySince < 0) { _noGameplaySince = Time.unscaledTime; return; }
                if (Time.unscaledTime - _noGameplaySince < 2f) return;

                // Leader is back on the Tour screens: send the updated Tour (rewards, shop) and park the party in the menu.
                _songActive = false;
                SendTourNow("after song");
                GlobalVariables.Social?.SetRoomStateToMenu();
                CoopNet.Log("online tour: song over, party back to the menu to wait for the next song");
            }
            catch (Exception e) { CoopNet.Log("online tour tick: " + e.Message); _songActive = false; }
        }

        // member

        private static readonly System.Collections.Generic.Dictionary<string, string> _acks = new();

        private static void OnMessage(string kind, JsonObject payload)
        {
            if (kind != "tour.ready" || !IsHost()) return;
            var from = payload?["acct"]?.ToString() ?? "?";
            _acks[from] = payload?["h"]?.ToString() ?? "";
            CoopNet.Log($"online tour: {from} has the Tour loaded");
        }

        private static bool AllAcked()
        {
            foreach (var peer in CoopNet.Peers.Keys)
                if (!_acks.TryGetValue(peer, out var h) || h != _lastHash) return false;
            return true;
        }
    }
}

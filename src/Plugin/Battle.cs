using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using RebirthClient.Gameplay.Controllers;
using UnityEngine;

namespace StageTourEnhanced
{
    /// Guitar Hero III-style Battle for local multiplayer Quickplay.
    /// Each player has a health meter (shown in the game's own health bar): misses drain it, hits refill a little.
    /// Completing a Stage Power phrase gives a random attack (up to 3 held); pressing Stage Power fires the
    /// oldest one at the opponent. Health hits zero = you lose. Near the end of the song it's Sudden Death:
    /// no healing, and every attack is Death Drain. Whoever has more health when the song ends wins.
    internal static class Battle
    {
        /// Set by the BATTLE button on the Play menu; cleared by picking any other mode there.
        public static bool Selected;
        public static ConfigEntry<bool> DebugSolo;
        public static ConfigEntry<string> LeftyMode;

        public enum Attack { LeftyFlip, AmpOverload, BrokenString, Whammy, Steal, DeathDrain }

        private const int MaxHeld = 3;
        private const float StartHealth = 0.6f, MissDamage = 0.035f, OverstrumDamage = 0.02f, HitHeal = 0.006f;
        private const float SuddenDeathAt = 0.85f;

        internal sealed class Fighter
        {
            public int Index;
            public string Name;
            public HighwayController Controller;
            public RebirthCommon.Engine.EngineConfig Config;
            public Func<RebirthCommon.Engine.EngineStats> Stats;
            public bool Drums, Pad;
            public int Slot, Slots = 1;   // position among the highways on screen, left to right
            public float Health = StartHealth;
            public bool Out;
            public readonly List<Attack> Held = new();
            public int LastPhrases = -1, LastMissed = -1, LastHit = -1, LastOverstrums = -1;
            public bool SpHeld, TiltHeld;
            public float FireRequestedAt = -1f, LastFire;
            // effects on this player
            public float LeftyUntil, AmpUntil, DrainUntil;
            public bool WhammyActive; public float WhammyUntil, WhammyProgress, LastWhammyValue = float.NaN;
            public int BrokenLane = -1, BrokenTaps; public float BrokenUntil; public bool BrokenDown;
            public readonly Fx Fx = new();
            // what the HUD pops up over this player's highway
            public string Popup; public Color PopupColor = Color.white; public float PopupAt = -10f;
            public void Pop(string text, Color color) { Popup = text; PopupColor = color; PopupAt = Time.unscaledTime; }
        }

        private static readonly List<Fighter> _fighters = new();
        private static IntPtr _gm;
        private static bool _active, _over, _suddenDeath;
        private static float _endAt = -1f;
        private static string _winner;
        private static float _nextSoloAttack;
        private static int _soloCycle;
        private static readonly System.Random _rng = new();
        private static Harmony _harmony;
        private static readonly List<System.Reflection.MethodBase> _inputHooks = new();

        public static bool Active => _active;

        public static void Init(ConfigFile config, Harmony harmony)
        {
            _harmony = harmony;
            DebugSolo = config.Bind("Battle", "DebugSolo", false, "Testing only: battle with one player; you get an attack every 9 seconds and Star Power fires it at yourself.");
            LeftyMode = config.Bind("Battle", "LeftyFlipStyle", "game", "How Lefty Flip mirrors the highway: game (the game's own lefty mode), transform or projection.");
            var check = AccessTools.Method(typeof(RebirthClient.Gameplay.GameplayManager), "CheckBandFailed");
            if (check != null) harmony.Patch(check, prefix: new HarmonyMethod(typeof(Battle), nameof(CheckBandFailedPrefix)));
        }

        // The battle decides who loses; the game's own band-fail never ends a battle song.
        private static bool CheckBandFailedPrefix() => !_active;

        // start / stop

        private static void TryStart(RebirthClient.Gameplay.GameplayManager gm)
        {
            if (!Selected) return;
            if (gm.GameplayType != RebirthCommon.Info.GameplayType.Quickplay) return;
            try { if (RebirthClient.Common.GlobalVariables.Social?.IsInRoom == true) return; } catch { }
            var controllers = gm._controllers;
            if (controllers == null || controllers.Count == 0) return;

            var list = new List<Fighter>();
            for (int i = 0; i < controllers.Count; i++)
            {
                var hc = controllers[i]?.TryCast<HighwayController>();
                if (hc == null) continue;
                var player = hc.Player;
                if (player == null || player.TryCast<RebirthClient.Common.Players.LocalPlayer>() == null) continue;
                var cfg = hc.EngineConfig;
                if (cfg == null || cfg._HealthBar_k__BackingField == null || cfg._StarPowerProvider_k__BackingField == null) continue;
                var f = new Fighter
                {
                    Index = list.Count,
                    Name = player._Profile_k__BackingField?._Name_k__BackingField ?? ("P" + (list.Count + 1)),
                    Controller = hc,
                    Config = cfg,
                    Drums = hc.TryCast<FourLaneDrumsController>() != null,
                    Pad = hc.TryCast<PadController>() != null,
                    Stats = StatsGetter(hc),
                };
                list.Add(f);
            }
            // Highways are laid out left to right in the order the game created them.
            var all = new List<IntPtr>();
            for (int i = 0; i < controllers.Count; i++) { var hc = controllers[i]?.TryCast<HighwayController>(); if (hc != null) all.Add(hc.Pointer); }
            foreach (var f in list) { f.Slot = Math.Max(0, all.IndexOf(f.Controller.Pointer)); f.Slots = Math.Max(1, all.Count); }
            int needed = DebugSolo.Value ? 1 : 2;
            if (list.Count < needed) return;

            _fighters.Clear();
            _fighters.AddRange(list);
            _lastSt = -1f;
            _active = true; _over = false; _suddenDeath = false; _endAt = -1f; _winner = null;
            _nextSoloAttack = Time.unscaledTime + 6f; _soloCycle = 0;
            HookInput(true);
            BattleHud.Start();
            Plugin.L.LogInfo($"Battle: {string.Join(" vs ", _fighters.Select(f => f.Name))}{(DebugSolo.Value ? " (solo test)" : "")}");
            BattleHud.Banner("BATTLE!", 2.5f);
        }

        private static void Stop()
        {
            if (!_active) return;
            foreach (var f in _fighters) { try { f.Fx.Reset(f.Controller); } catch { } }
            _fighters.Clear();
            _active = false;
            HookInput(false);
            BattleHud.Stop();
            if (_winner != null) VoteHud.Toast($"Battle: {_winner} wins!");
        }

        private static Func<RebirthCommon.Engine.EngineStats> StatsGetter(HighwayController hc)
        {
            var ff = hc.TryCast<FiveFretController>();
            if (ff != null) return () => ff._engine?.GetStats();
            var dr = hc.TryCast<FourLaneDrumsController>();
            if (dr != null) return () => dr._engine?.GetStats();
            // Other highway types: find their engine by name.
            var real = hc.GetIl2CppType().FullName;
            object typed = null;
            foreach (var t in new[] { typeof(PadController) })
            {
                var m = typeof(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase).GetMethod("TryCast")!.MakeGenericMethod(t);
                typed = m.Invoke(hc, null);
                if (typed != null) break;
            }
            var prop = typed?.GetType().GetProperty("_engine");
            if (prop == null) return () => null;
            return () =>
            {
                var eng = prop.GetValue(typed);
                return eng?.GetType().GetMethod("GetStats")?.Invoke(eng, null) as RebirthCommon.Engine.EngineStats;
            };
        }

        // every frame

        public static void Tick()
        {
            var gm = GameScene.Gameplay;
            if (gm == null) { Stop(); _gm = IntPtr.Zero; return; }
            if (gm.Pointer != _gm)
            {
                Stop();
                _gm = gm.Pointer;
                _startTries = 0;
            }
            if (!_active)
            {
                // Players' highways are set up a moment after the scene loads.
                if (_startTries < 600 && Time.frameCount % 10 == 0) { _startTries++; try { TryStart(gm); } catch (Exception e) { Plugin.L.LogWarning("Battle start: " + e.Message); _startTries = 600; } }
                return;
            }
            try { Update(gm); }
            catch (Exception e) { Plugin.L.LogWarning("Battle: " + e); Stop(); }
        }

        private static int _startTries;
        private static float _st, _lastSt = -1f;   // song clock in seconds: stops while paused
        public static float SongNow => _st;
        private static float _lastMoving;

        private static float SongProgress(RebirthClient.Gameplay.GameplayManager gm)
        {
            long now = gm._SongTime_k__BackingField._Value_k__BackingField;
            long end = gm._EndTime_k__BackingField._Value_k__BackingField;
            return end > 0 ? Mathf.Clamp01((float)now / end) : 0f;
        }

        private static void Update(RebirthClient.Gameplay.GameplayManager gm)
        {
            float now = Time.unscaledTime;
            _st = gm._SongTime_k__BackingField._Value_k__BackingField / 1_000_000f;
            float dt = _lastSt < 0 ? 0f : Mathf.Clamp(_st - _lastSt, 0f, 0.1f);
            _lastSt = _st;
            bool paused = dt <= 0f;
            if (!paused) _lastMoving = now;
            bool pauseMenu = now - _lastMoving > 0.3f;

            if (!_suddenDeath && !_over && SongProgress(gm) >= SuddenDeathAt && !DebugSolo.Value)
            {
                _suddenDeath = true;
                BattleHud.Banner("SUDDEN DEATH", 3f);
                Plugin.L.LogInfo("Battle: sudden death");
            }

            foreach (var f in _fighters)
            {
                var spp = f.Config._StarPowerProvider_k__BackingField;
                var hb = f.Config._HealthBar_k__BackingField;

                // Stage Power phrases give attacks instead of Stage Power.
                int phrases = spp.PhrasesHit;
                if (f.LastPhrases < 0) f.LastPhrases = phrases;
                if (phrases > f.LastPhrases && !_over)
                {
                    for (int k = f.LastPhrases; k < phrases; k++) GiveAttack(f);
                    f.LastPhrases = phrases;
                }
                if (spp.IsStarPowerActive) spp.ReleaseStarPower(true);
                spp._TickAmount_k__BackingField = 0;

                // Stage Power button / tilt fires the oldest attack.
                bool sp = spp.IsStarPowerInputHeld, tilt = spp.IsTiltInputHeld;
                if ((sp && !f.SpHeld) || (tilt && !f.TiltHeld)) f.FireRequestedAt = now;
                f.SpHeld = sp; f.TiltHeld = tilt;
                if (f.FireRequestedAt > 0 && now - f.LastFire > 0.3f && !paused)
                {
                    f.FireRequestedAt = -1f;
                    f.LastFire = now;
                    if (f.Held.Count > 0 && !_over && !f.Out) Fire(f, f.Held[0]);
                }

                // Health: misses and overstrums hurt, hits heal a little (not in sudden death).
                var stats = f.Stats();
                if (stats != null)
                {
                    int missed = stats.NotesMissed, hit = stats.NotesHit, over = stats.Overstrums;
                    if (f.LastMissed >= 0 && !_over)
                    {
                        float miss = _suddenDeath ? MissDamage * 1.5f : MissDamage;
                        f.Health -= Math.Max(0, missed - f.LastMissed) * miss;
                        f.Health -= Math.Max(0, over - f.LastOverstrums) * OverstrumDamage;
                        if (!_suddenDeath) f.Health += Math.Max(0, hit - f.LastHit) * HitHeal;
                    }
                    f.LastMissed = missed; f.LastHit = hit; f.LastOverstrums = over;
                }
                if (_st < f.DrainUntil && !_over) f.Health -= 0.06f * dt;
                if (DebugSolo.Value && _fighters.Count == 1) f.Health = Mathf.Max(f.Health, 0.3f); // only when there's nobody to lose to
                f.Health = Mathf.Clamp01(f.Health);
                try { hb._TickAmount_k__BackingField = (long)(Mathf.Max(f.Health, 0.001f) * hb.MaxTicks); } catch { }

                // Whammy attack: clear it by working the whammy bar.
                if (f.WhammyActive)
                {
                    float w = WhammyValue(f);
                    if (!float.IsNaN(f.LastWhammyValue) && !float.IsNaN(w)) f.WhammyProgress += Math.Abs(w - f.LastWhammyValue);
                    f.LastWhammyValue = w;
                    if (f.WhammyProgress >= 4.5f || _st > f.WhammyUntil) { f.WhammyActive = false; BattleHud.Event($"{f.Name} shook off the Whammy"); f.Pop("WHAMMY CLEARED", new Color(0.4f, 1f, 0.5f)); }
                }
                if (f.BrokenLane >= 0 && _st > f.BrokenUntil) { f.BrokenLane = -1; BattleHud.Event($"{f.Name}'s string is fixed"); }

                if (f.Health <= 0f && !f.Out && !_over) { f.Out = true; Plugin.L.LogInfo($"Battle: {f.Name} is out"); }

                f.Fx.Apply(f, _st, paused);
            }

            // Last one standing.
            if (!_over)
            {
                var alive = _fighters.Where(x => !x.Out).ToList();
                if (_fighters.Count > 1 && alive.Count <= 1) EndBattle(alive.Count == 1 ? alive[0] : null, gm, now);
                else if (gm._songEndHandled || SongProgress(gm) >= 0.999f) EndBattle(_fighters.Count > 1 ? _fighters.OrderByDescending(x => x.Health).First() : null, gm, now, songEnded: true);
            }
            else if (_endAt > 0 && now >= _endAt)
            {
                _endAt = -1f;
                if (!gm._songEndHandled)
                {
                    Plugin.L.LogInfo("Battle: ending the song");
                    try { gm.FinishSong(); } catch (Exception e) { Plugin.L.LogWarning("Battle: couldn't end the song: " + e.Message); }
                }
            }

            if (DebugSolo.Value && now >= _nextSoloAttack && _fighters.Count > 0 && !_over)
            {
                // Test mode: you get each attack in turn; press Star Power to fire it at yourself.
                _nextSoloAttack = now + 9f;
                var a = (Attack)(_soloCycle++ % Enum.GetValues(typeof(Attack)).Length);
                var me = _fighters[0];
                if (me.Held.Count >= MaxHeld) me.Held.RemoveAt(0);
                me.Held.Add(a);
                me.Pop("GOT " + Pretty(a).ToUpperInvariant() + "!", new Color(1f, 0.85f, 0.25f));
                Sound(me, me.Controller._stagePowerAvailableSound, "attack ready");
            }

            BattleHud.Update(_fighters, _suddenDeath, pauseMenu && !_over);
        }

        private static void EndBattle(Fighter winner, RebirthClient.Gameplay.GameplayManager gm, float now, bool songEnded = false)
        {
            _over = true;
            _winner = winner?.Name;
            BattleHud.Banner(winner == null ? "DRAW!" : $"{winner.Name.ToUpperInvariant()} WINS!", 4f);
            Plugin.L.LogInfo($"Battle over: {(winner == null ? "draw" : winner.Name + " wins")}{(songEnded ? " (song ended)" : "")}");
            foreach (var f in _fighters) { f.LeftyUntil = f.AmpUntil = f.DrainUntil = 0; f.WhammyActive = false; f.BrokenLane = -1; }
            if (!songEnded) _endAt = now + 3.5f;
        }

        private static float WhammyValue(Fighter f)
        {
            try { return f.Config._WhammyProvider_k__BackingField?._currentWhammyValue ?? float.NaN; } catch { return float.NaN; }
        }

        // attacks

        private static void GiveAttack(Fighter f)
        {
            Attack a;
            if (_suddenDeath) a = Attack.DeathDrain;
            else
            {
                var pool = new List<Attack> { Attack.LeftyFlip, Attack.AmpOverload, Attack.BrokenString, Attack.Whammy, Attack.Steal, Attack.DeathDrain };
                a = pool[_rng.Next(pool.Count)];
            }
            if (f.Held.Count >= MaxHeld) f.Held.RemoveAt(0);
            f.Held.Add(a);
            BattleHud.Event($"{f.Name} got {Pretty(a)}!");
            f.Pop("GOT " + Pretty(a).ToUpperInvariant() + "!", new Color(1f, 0.85f, 0.25f));
            Sound(f, f.Controller._stagePowerAvailableSound, "attack ready");
        }

        private static Fighter TargetFor(Fighter from)
        {
            if (DebugSolo.Value) return from;
            return _fighters.Where(x => x != from && !x.Out).OrderByDescending(x => x.Health).FirstOrDefault();
        }

        private static void Fire(Fighter from, Attack a)
        {
            var to = TargetFor(from);
            if (to == null) return;
            from.Held.Remove(a);
            float now = _st;
            if (a == Attack.Whammy && (to.Drums || to.Pad)) a = Attack.AmpOverload; // drums and arcade have no whammy bar
            switch (a)
            {
                case Attack.LeftyFlip: to.LeftyUntil = now + 7f; break;
                case Attack.AmpOverload: to.AmpUntil = now + 6f; break;
                case Attack.DeathDrain: to.DrainUntil = now + 6f; break;
                case Attack.Whammy:
                    to.WhammyActive = true; to.WhammyProgress = 0f; to.LastWhammyValue = float.NaN; to.WhammyUntil = now + 10f; break;
                case Attack.BrokenString:
                    to.BrokenLane = to.Drums ? 1 + _rng.Next(4) : to.Pad ? _rng.Next(4) : _rng.Next(5); // arcade: lanes 1-4 exist on both 4- and 5-lane
                    to.BrokenTaps = 0; to.BrokenDown = false; to.BrokenUntil = now + 10f; break;
                case Attack.Steal:
                    if (to.Held.Count > 0 && to != from)
                    {
                        var stolen = to.Held[^1];
                        to.Held.RemoveAt(to.Held.Count - 1);
                        if (from.Held.Count < MaxHeld) from.Held.Add(stolen);
                        BattleHud.Event($"{from.Name} stole {Pretty(stolen)} from {to.Name}!");
                        from.Pop("STOLE " + Pretty(stolen).ToUpperInvariant() + "!", new Color(0.5f, 0.85f, 1f));
                        to.Pop(Pretty(stolen).ToUpperInvariant() + " STOLEN!", new Color(1f, 0.35f, 0.3f));
                        Sound(from, from.Controller._stagePowerActivateSound, "steal");
                    }
                    else { BattleHud.Event($"{from.Name} tried to steal... nothing to take!"); from.Pop("STEAL MISSED: NOTHING TO TAKE", new Color(0.7f, 0.7f, 0.7f)); }
                    return;
            }
            BattleHud.Event(DebugSolo.Value ? $"Test: {Pretty(a)}" : $"{from.Name} hit {to.Name} with {Pretty(a)}!");
            if (to != from) from.Pop(Pretty(a).ToUpperInvariant() + " > " + to.Name.ToUpperInvariant(), new Color(0.5f, 0.85f, 1f));
            to.Pop(Pretty(a).ToUpperInvariant() + "!", new Color(1f, 0.35f, 0.3f));
            Sound(from, from.Controller._stagePowerActivateSound, "attack fired");
            if (to != from) Sound(to, to.Controller._streakLossSound, "hit");
            Plugin.L.LogInfo($"Battle: {from.Name} -> {Pretty(a)} -> {to.Name}");
        }

        private static void Sound(Fighter f, FMODUnity.StudioEventEmitter emitter, string what)
        {
            try { if (emitter != null) f.Controller.PlaySound(emitter, "battle " + what); } catch { }
        }

        public static string Pretty(Attack a) => a switch
        {
            Attack.LeftyFlip => "Lefty Flip",
            Attack.AmpOverload => "Amp Overload",
            Attack.BrokenString => "Broken String",
            Attack.Whammy => "Whammy",
            Attack.Steal => "Steal",
            Attack.DeathDrain => "Death Drain",
            _ => a.ToString(),
        };

        public static string LaneName(Fighter f, int lane)
        {
            if (f.Drums) return lane switch { 1 => "RED", 2 => "YELLOW", 3 => "BLUE", 4 => "GREEN", _ => "?" };
            if (f.Pad) return "LANE " + (lane + 1);
            return lane switch { 0 => "GREEN", 1 => "RED", 2 => "YELLOW", 3 => "BLUE", 4 => "ORANGE", _ => "?" };
        }

        // input: Broken String swallows one fret until it's tapped 5 times

        private static void HookInput(bool on)
        {
            try
            {
                if (on && _inputHooks.Count == 0)
                {
                    foreach (var t in new[] { typeof(FiveFretController), typeof(FourLaneDrumsController), typeof(PadController) })
                    {
                        var m = AccessTools.Method(t, "QueueInput");
                        if (m == null) continue;
                        _harmony.Patch(m, prefix: new HarmonyMethod(typeof(Battle), nameof(QueueInputPrefix)));
                        _inputHooks.Add(m);
                    }
                }
                else if (!on && _inputHooks.Count > 0)
                {
                    foreach (var m in _inputHooks) _harmony.Unpatch(m, HarmonyPatchType.Prefix, _harmony.Id);
                    _inputHooks.Clear();
                }
            }
            catch (Exception e) { Plugin.L.LogWarning("Battle input hook: " + e.Message); }
        }

        private static bool QueueInputPrefix(PlayerController __instance, ref RebirthCommon.Input.GameInput input)
        {
            if (!_active) return true;
            try
            {
                Fighter f = null;
                foreach (var x in _fighters) if (x.Controller.Pointer == __instance.Pointer) { f = x; break; }
                if (f == null) return true;
                int action = input.Action;
                bool pressed = input.Value > 0.5f;
                if (!f.Drums && !f.Pad && (action == 10 || action == 11) && pressed) f.FireRequestedAt = Time.unscaledTime;
                if (f.Pad && action == 5 && pressed) f.FireRequestedAt = Time.unscaledTime;
                if (f.BrokenLane < 0) return true;
                int lane = action;
                if (f.Drums && action >= 5 && action <= 7) lane = action - 3; // cymbals share the pad's lane
                if (lane != f.BrokenLane) return true;
                if (pressed && !f.BrokenDown)
                {
                    f.BrokenTaps++;
                    if (f.BrokenTaps >= 5) { f.BrokenLane = -1; BattleHud.Event($"{f.Name} fixed the string!"); f.Pop("STRING FIXED", new Color(0.4f, 1f, 0.5f)); }
                }
                f.BrokenDown = pressed;
                return false;
            }
            catch { return true; }
        }
    }

    /// Visual attack effects on one player's highway: done through that highway's own camera.
    internal sealed class Fx
    {
        private Camera _cam;
        private Matrix4x4 _baseProj;
        private bool _projTouched;
        private Transform _flipRoot, _flipCam;
        private Vector3 _rootScale, _camScale;
        private bool _flipped;

        private Camera Cam(HighwayController hc)
        {
            if (_cam == null) _cam = hc.Highway?._Camera_k__BackingField?._Camera_k__BackingField;
            return _cam;
        }

        public void Apply(Battle.Fighter f, float now, bool paused)
        {
            var cam = Cam(f.Controller);
            if (cam == null) return;
            bool lefty = now < f.LeftyUntil, amp = now < f.AmpUntil, sway = f.WhammyActive; // now = song seconds

            bool useProjLefty = Battle.LeftyMode.Value == "projection";
            if (Battle.LeftyMode.Value == "transform") SetTransformFlip(f.Controller, lefty);
            else if (!useProjLefty) SetGameFlip(f.Controller, lefty);

            if (lefty && useProjLefty || amp || sway)
            {
                if (!_projTouched) { _baseProj = cam.projectionMatrix; _projTouched = true; }
                var m = Matrix4x4.identity;
                float t = Time.unscaledTime;
                if (sway) m = Matrix4x4.Rotate(Quaternion.Euler(0, 0, Mathf.Sin(t * 5f) * 9f)) * m;
                if (amp && !paused)
                {
                    float dx = (Mathf.PerlinNoise(t * 18f, 0.3f) - 0.5f) * 0.12f;
                    float dy = (Mathf.PerlinNoise(0.7f, t * 18f) - 0.5f) * 0.12f;
                    m = Matrix4x4.Translate(new Vector3(dx, dy, 0)) * Matrix4x4.Rotate(Quaternion.Euler(0, 0, (Mathf.PerlinNoise(t * 9f, 2f) - 0.5f) * 10f)) * m;
                }
                if (lefty && useProjLefty) m = Matrix4x4.Scale(new Vector3(-1, 1, 1)) * m;
                cam.projectionMatrix = m * _baseProj;
            }
            else if (_projTouched)
            {
                cam.projectionMatrix = _baseProj;
                cam.ResetProjectionMatrix();
                var auto = cam.projectionMatrix;
                if (!Close(auto, _baseProj)) cam.projectionMatrix = _baseProj;
                _projTouched = false;
            }
        }

        private static bool Close(Matrix4x4 a, Matrix4x4 b)
        {
            for (int i = 0; i < 16; i++) if (Math.Abs(a[i] - b[i]) > 1e-4f) return false;
            return true;
        }

        // Mirror the highway's objects; if the camera sits inside them, mirror it back so the picture flips.
        private void SetTransformFlip(HighwayController hc, bool on)
        {
            if (on == _flipped) return;
            var hw = hc.Highway;
            if (hw == null) return;
            if (on)
            {
                _flipRoot = hw.transform;
                _rootScale = _flipRoot.localScale;
                _flipRoot.localScale = new Vector3(-_rootScale.x, _rootScale.y, _rootScale.z);
                var cam = Cam(hc);
                _flipCam = cam != null && cam.transform.IsChildOf(_flipRoot) ? cam.transform : null;
                if (_flipCam != null) { _camScale = _flipCam.localScale; _flipCam.localScale = new Vector3(-_camScale.x, _camScale.y, _camScale.z); }
            }
            else
            {
                if (_flipRoot != null) _flipRoot.localScale = _rootScale;
                if (_flipCam != null) _flipCam.localScale = _camScale;
                _flipRoot = null; _flipCam = null;
            }
            _flipped = on;
        }

        private bool _gameFlipped, _origLefty;

        // The game's own lefty mode, switched to the opposite of the player's setting while the attack lasts.
        private void SetGameFlip(HighwayController hc, bool on)
        {
            if (on == _gameFlipped) return;
            var hw = hc.Highway;
            if (hw == null) return;
            try
            {
                if (on) { _origLefty = hw.LeftyFlip; hw.SetLeftyFlip(!_origLefty); }
                else hw.SetLeftyFlip(_origLefty);
                _gameFlipped = on;
            }
            catch (Exception e) { Plugin.L.LogWarning("Battle lefty flip: " + e.Message); _gameFlipped = on; }
        }

        public void Reset(HighwayController hc)
        {
            SetTransformFlip(hc, false);
            SetGameFlip(hc, false);
            var cam = Cam(hc);
            if (cam != null && _projTouched) { cam.projectionMatrix = _baseProj; cam.ResetProjectionMatrix(); _projTouched = false; }
        }

    }
}

namespace StageTourEnhanced
{
    /// The BATTLE button on the Play menu (a copy of Quickplay that arms Battle), and a reminder line on
    /// the difficulty screen while Battle is armed.
    internal static class BattleSetup
    {
        private static float _next;
        private static GameObject _button;
        private static IntPtr _menu;
        private static readonly Dictionary<IntPtr, string> _previewOriginal = new();
        private static bool _previewOverridden;

        private const string Title = "BATTLE";
        private const string Description = "Guitar Hero III-style battle for 2 or more players on this PC. Finish Stage Power phrases to earn attacks, then press Star Power to hit your rival with Lefty Flip, Broken String, Whammy and more. Empty their health to win!";

        private static RebirthClient.Menu.MainMenu.MainMenu _mm;
        private static float _nextFind;

        public static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.1f;
            if (GameScene.InSong) return; // menus only: no scene searches while a song is playing
            try { PlayMenu(); } catch (Exception e) { CoopNet.Log("battle menu: " + e.Message); _next = Time.unscaledTime + 5f; }
            try { DifficultyHint(); } catch (Exception e) { CoopNet.Log("battle hint: " + e.Message); }
        }

        private static void PlayMenu()
        {
            if (_mm == null && Time.unscaledTime >= _nextFind)
            {
                _nextFind = Time.unscaledTime + 1f;
                _mm = UnityEngine.Object.FindObjectOfType<RebirthClient.Menu.MainMenu.MainMenu>();
            }
            var mm = _mm;
            if (mm == null) { _button = null; _menu = IntPtr.Zero; return; }
            var playSub = mm._playSubMenu;
            if (playSub == null) return;
            if (_button == null || mm.Pointer != _menu) { _menu = mm.Pointer; _button = null; Build(mm, playSub); }
            if (_button == null) return;

            bool online = false;
            try { online = RebirthClient.Common.GlobalVariables.Social?.IsInRoom == true; } catch { }
            if (_button.activeSelf == online) _button.SetActive(!online);

            // While BATTLE is highlighted, the preview panel describes Battle instead of Quickplay.
            var nav = _button.GetComponent<RebirthClient.Common.Menu.Navigatable>();
            bool selected = nav != null && nav._Selected_k__BackingField && playSub.alpha > 0.5f;
            if (selected) OverridePreview(mm);
            else if (_previewOverridden) RestorePreview();
        }

        private static void Build(RebirthClient.Menu.MainMenu.MainMenu mm, CanvasGroup playSub)
        {
            var buttons = playSub.GetComponentsInChildren<RebirthClient.Common.Menu.AsyncButtonNavigatable>(true);
            if (buttons == null || buttons.Length == 0) return;
            var quick = buttons[0];
            foreach (var bt in buttons)
            {
                var t = bt.GetComponentInChildren<TMPro.TMP_Text>(true);
                if (t != null && t.text != null && t.text.ToUpperInvariant().Contains("QUICK")) { quick = bt; break; }
            }
            var existing = quick.transform.parent.Find("STE_Battle");
            if (existing != null) { _button = existing.gameObject; return; }

            bool was = quick.gameObject.activeSelf;
            quick.gameObject.SetActive(false);
            GameObject go;
            try { go = UnityEngine.Object.Instantiate(quick.gameObject, quick.transform.parent); }
            finally { quick.gameObject.SetActive(was); }
            go.name = "STE_Battle";
            go.transform.SetSiblingIndex(quick.transform.GetSiblingIndex() + 1);
            foreach (var loc in go.GetComponentsInChildren<RebirthClient.Common.Localization.LocalizeText>(true)) UnityEngine.Object.DestroyImmediate(loc);
            foreach (var t in go.GetComponentsInChildren<TMPro.TMP_Text>(true)) t.text = Title;
            go.SetActive(true);
            _button = go;

            // BATTLE keeps Quickplay's own actions (choose a song, then set up the band) and arms Battle.
            var nav = go.GetComponent<RebirthClient.Common.Menu.AsyncButtonNavigatable>();
            nav?.AddOnSubmitAsyncListener(Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction<RebirthClient.Common.Menu.AsyncButtonNavigatable.Context>>(
                new Action<RebirthClient.Common.Menu.AsyncButtonNavigatable.Context>(_ => { Battle.Selected = true; Plugin.L.LogInfo("Battle mode picked"); })));
            // Every other mode on this menu turns Battle off.
            foreach (var bt in buttons)
                bt.AddOnSubmitAsyncListener(Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction<RebirthClient.Common.Menu.AsyncButtonNavigatable.Context>>(
                    new Action<RebirthClient.Common.Menu.AsyncButtonNavigatable.Context>(_ => Battle.Selected = false)));
            CoopNet.Log("battle: BATTLE button added to the Play menu");
        }

        private static void OverridePreview(RebirthClient.Menu.MainMenu.MainMenu mm)
        {
            var preview = mm._currentPreview;
            if (preview == null) return;
            var texts = preview.GetComponentsInChildren<TMPro.TMP_Text>(true).Where(t => t != null && !string.IsNullOrWhiteSpace(t.text)).ToList();
            if (texts.Count == 0) return;
            if (!_previewOverridden)
            {
                _previewOriginal.Clear();
                foreach (var t in texts) _previewOriginal[t.Pointer] = t.text;
            }
            var shortest = texts.OrderBy(t => (_previewOriginal.TryGetValue(t.Pointer, out var o) ? o : t.text).Length).First();
            var longest = texts.OrderByDescending(t => (_previewOriginal.TryGetValue(t.Pointer, out var o) ? o : t.text).Length).First();
            if (shortest.text != Title) shortest.text = Title;
            if (longest.Pointer != shortest.Pointer && longest.text != Description) longest.text = Description;
            _previewOverridden = true;
        }

        private static void RestorePreview()
        {
            foreach (var t in UnityEngine.Object.FindObjectsOfType<TMPro.TMP_Text>(true))
                if (t != null && _previewOriginal.TryGetValue(t.Pointer, out var o)) t.text = o;
            _previewOriginal.Clear();
            _previewOverridden = false;
        }

        private static void DifficultyHint()
        {
            var note = InstrumentFilter.Note;
            if (!Battle.Selected && note == null) { BattleSetupHint.Hide(); return; }
            var ds = UnityEngine.Object.FindObjectOfType<RebirthClient.Menu.DifficultySelect.DifficultySelect>();
            if (ds == null || !ds.isActiveAndEnabled) { BattleSetupHint.Hide(); return; }
            if (note != null) { BattleSetupHint.Show($"<color=#FF8060>{note}</color>"); return; }
            int players = BandSetup.LocalPlayerCount();
            BattleSetupHint.Show(players >= 2
                ? "<color=#FFD24A><b>BATTLE MODE</b></color>   <size=80%>Stage Power phrases give attacks, Star Power fires them</size>"
                : "<color=#FFD24A><b>BATTLE MODE</b></color>   <size=80%>needs 2 or more players on this PC</size>");
        }
    }

    /// A single line at the bottom of the setup screen.
    internal static class BattleSetupHint
    {
        private static GameObject _root;
        private static TMPro.TextMeshProUGUI _text;

        public static void Hide() { if (_root != null) { UnityEngine.Object.Destroy(_root); _root = null; _text = null; } }

        public static void Show(string text)
        {
            if (_root == null)
            {
                TMPro.TMP_FontAsset font = null;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<TMPro.TextMeshProUGUI>()) if (t != null && t.font != null) { font = t.font; break; }
                if (font == null) return;
                _root = new GameObject("STE Battle Setup");
                var canvas = _root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 29500;
                var scaler = _root.AddComponent<UnityEngine.UI.CanvasScaler>();
                scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080); scaler.matchWidthOrHeight = 1f;
                var bgGo = new GameObject("Bg"); bgGo.transform.SetParent(_root.transform, false);
                var bg = bgGo.AddComponent<UnityEngine.UI.Image>(); bg.color = new Color(0, 0, 0, 0.75f); bg.raycastTarget = false;
                var rt = bg.rectTransform; rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f); rt.pivot = new Vector2(0.5f, 0f);
                rt.anchoredPosition = new Vector2(0, 96); rt.sizeDelta = new Vector2(1100, 56);
                var tGo = new GameObject("Text"); tGo.transform.SetParent(bgGo.transform, false);
                _text = tGo.AddComponent<TMPro.TextMeshProUGUI>();
                _text.font = font; _text.fontSize = 30; _text.alignment = TMPro.TextAlignmentOptions.Center; _text.raycastTarget = false; _text.richText = true;
                var trt = _text.rectTransform; trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one; trt.offsetMin = trt.offsetMax = Vector2.zero;
            }
            if (_text.text != text) _text.text = text;
        }
    }
}

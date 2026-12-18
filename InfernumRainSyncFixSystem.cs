using System;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.ModLoader;

namespace InfernumMPFix
{
    /// <summary>
    /// Standalone minimally-invasive multiplayer compatibility fix for InfernumMode on dedicated servers.
    /// Eliminates per-tick MessageID.WorldData (packet 7) storms triggered by:
    /// 1. CryogenBehaviorOverride.PreAI calling Utilities.StartRain(worldSync: true) and
    ///    CalamityWorld.StopRain(worldSync: true) on the exact same tick (120 WorldData/s).
    /// 2. LostColosseum.ManageSandstorm() calling Sandstorm.StopSandstorm() every tick (60 WorldData/s)
    ///    even when no sandstorm is active, plus WorldUpdatingSystem calling StopRain() every tick (another 60 WorldData/s).
    /// 3. Other Infernum bosses (AquaticScourge, Yharon, Providence, MoonLord, CalamitasShadow, OldDuke, StormWeaver)
    ///    calling StartRain / StopRain every tick with worldSync = true when rain state did not change.
    /// </summary>
    public class InfernumRainSyncFixSystem : ModSystem
    {
        private const uint RainWorldSyncCooldownTicks = 30u;

        private delegate void OrigStartRain(bool torrentialTear, bool maxSeverity, bool worldSync);
        private delegate void OrigStopRain(bool clearWeather, bool worldSync);
        private delegate bool OrigIsLoadingEnabled(object self, Mod mod);

        private static uint _lastRainWorldSyncTick = uint.MaxValue;
        private static int _cryogenPatches;
        private static bool _hookedStartRain;
        private static bool _hookedStopRain;
        private static bool _hookedStopSandstorm;
        private static int _calamityHuntLoadFixes;

        public override void Load()
        {
            _lastRainWorldSyncTick = uint.MaxValue;
            _cryogenPatches = 0;
            _hookedStartRain = false;
            _hookedStopRain = false;
            _hookedStopSandstorm = false;
            _calamityHuntLoadFixes = 0;

            // 0. Deterministic fix for CalamityHunt random IsLoadingEnabled items
            //    (FissionFlayer 1/222 and StrangeManPortrait 1/1000) which otherwise shift
            //    every subsequent ModItem ID by +1 on whichever side wins the RNG roll,
            //    corrupting MagicStorage items into placeholders and scrambling ImproveGame wands.
            TryFixCalamityHuntRandomLoad();

            if (!ModLoader.TryGetMod("InfernumMode", out Mod infernum))
            {
                Mod.Logger.Info($"[InfernumMPFix] Loaded (InfernumMode not present, CalamityHuntLoadFixes={_calamityHuntLoadFixes}).");
                return;
            }

            Assembly infernumAsm = infernum.Code;
            if (infernumAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            // 1. Direct in-place IL patch on CryogenBehaviorOverride.PreAI:
            //    flip worldSync (true -> false) on both StartRain and StopRain calls.
            try
            {
                Type cryoType = infernumAsm.GetType("InfernumMode.Content.BehaviorOverrides.BossAIs.Cryogen.CryogenBehaviorOverride");
                MethodInfo cryoPreAi = cryoType?.GetMethod("PreAI", AnyInst, null, new[] { typeof(NPC) }, null);
                if (cryoPreAi != null)
                {
                    MonoModHooks.Modify(cryoPreAi, il =>
                    {
                        var instrs = il.Instrs;
                        for (int i = 1; i < instrs.Count; i++)
                        {
                            if (instrs[i].OpCode != OpCodes.Call || !(instrs[i].Operand is MethodReference mr))
                                continue;

                            bool isStartRain = mr.Name == "StartRain" &&
                                               mr.DeclaringType.FullName == "InfernumMode.Utilities" &&
                                               mr.Parameters.Count == 3;
                            bool isStopRain = mr.Name == "StopRain" &&
                                              mr.DeclaringType.FullName == "CalamityMod.World.CalamityWorld" &&
                                              mr.Parameters.Count == 2;

                            if ((isStartRain || isStopRain) && instrs[i - 1].OpCode == OpCodes.Ldc_I4_1)
                            {
                                instrs[i - 1].OpCode = OpCodes.Ldc_I4_0;
                                _cryogenPatches++;
                            }
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"[InfernumMPFix] Failed to patch CryogenBehaviorOverride.PreAI: {ex.Message}");
            }

            // 2. Guard InfernumMode.Utilities.StartRain against redundant per-tick WorldData broadcasts on dedicated servers.
            try
            {
                Type utilType = infernumAsm.GetType("InfernumMode.Utilities");
                MethodInfo startRain = utilType?.GetMethod("StartRain", AnyStatic, null, new[] { typeof(bool), typeof(bool), typeof(bool) }, null);
                if (startRain != null)
                {
                    MonoModHooks.Add(startRain, (OrigStartRain orig, bool torrentialTear, bool maxSeverity, bool worldSync) =>
                    {
                        if (Main.dedServ && worldSync)
                        {
                            uint now = Main.GameUpdateCount;
                            bool onCooldown = _lastRainWorldSyncTick != uint.MaxValue &&
                                              unchecked(now - _lastRainWorldSyncTick) < RainWorldSyncCooldownTicks;
                            bool alreadyAtTargetRain = Main.raining && (!torrentialTear || Main.maxRaining >= 0.7f);

                            if (onCooldown || alreadyAtTargetRain)
                            {
                                worldSync = false;
                            }
                            else
                            {
                                _lastRainWorldSyncTick = now;
                            }
                        }

                        orig(torrentialTear, maxSeverity, worldSync);
                    });
                    _hookedStartRain = true;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"[InfernumMPFix] Failed to hook InfernumMode.Utilities.StartRain: {ex.Message}");
            }

            // 3. Guard CalamityWorld.StopRain (only when InfernumMode is loaded) against per-tick no-op WorldData broadcasts
            //    from Infernum bosses/subworlds (Cryogen, Yharon, Providence, LostColosseum, etc.).
            if (ModLoader.TryGetMod("CalamityMod", out Mod calamity) && calamity.Code != null)
            {
                try
                {
                    Type calWorldType = calamity.Code.GetType("CalamityMod.World.CalamityWorld");
                    MethodInfo stopRain = calWorldType?.GetMethod("StopRain", AnyStatic, null, new[] { typeof(bool), typeof(bool) }, null);
                    if (stopRain != null)
                    {
                        MonoModHooks.Add(stopRain, (OrigStopRain orig, bool clearWeather, bool worldSync) =>
                        {
                            if (Main.dedServ && worldSync)
                            {
                                uint now = Main.GameUpdateCount;
                                bool onCooldown = _lastRainWorldSyncTick != uint.MaxValue &&
                                                  unchecked(now - _lastRainWorldSyncTick) < RainWorldSyncCooldownTicks;
                                bool wasRaining = Main.raining;

                                if ((!wasRaining && !clearWeather) || onCooldown)
                                {
                                    worldSync = false;
                                }
                                else
                                {
                                    _lastRainWorldSyncTick = now;
                                }
                            }

                            orig(clearWeather, worldSync);
                        });
                        _hookedStopRain = true;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"[InfernumMPFix] Failed to hook CalamityWorld.StopRain: {ex.Message}");
                }
            }

            // 4. Guard Sandstorm.StopSandstorm() against per-tick no-op WorldData broadcasts on dedicated servers
            //    (e.g. LostColosseum.ManageSandstorm calling Sandstorm.StopSandstorm() every tick when already stopped).
            On_Sandstorm.StopSandstorm += OnStopSandstorm;
            _hookedStopSandstorm = true;

            Mod.Logger.Info($"[InfernumMPFix] Loaded (CryogenILPatches={_cryogenPatches}, StartRainHook={_hookedStartRain}, StopRainHook={_hookedStopRain}, StopSandstormHook={_hookedStopSandstorm}, CalamityHuntLoadFixes={_calamityHuntLoadFixes}).");
        }

        private void TryFixCalamityHuntRandomLoad()
        {
            if (!ModLoader.TryGetMod("CalamityHunt", out Mod hunt) || hunt.Code == null)
                return;

            Assembly huntAsm = hunt.Code;
            string[] targetTypes =
            {
                "CalamityHunt.Content.Items.Weapons.Melee.FissionFlayer",
                "CalamityHunt.Content.Items.Placeable.StrangeManPortrait"
            };

            const BindingFlags InstFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            for (int i = 0; i < targetTypes.Length; i++)
            {
                try
                {
                    Type itemType = huntAsm.GetType(targetTypes[i]);
                    MethodInfo ile = itemType?.GetMethod("IsLoadingEnabled", InstFlags, null, new[] { typeof(Mod) }, null);
                    if (ile != null)
                    {
                        MonoModHooks.Add(ile, (OrigIsLoadingEnabled orig, object self, Mod mod) => false);
                        _calamityHuntLoadFixes++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"[InfernumMPFix] Failed to patch {targetTypes[i]}.IsLoadingEnabled: {ex.Message}");
                }
            }
        }

        private static void OnStopSandstorm(On_Sandstorm.orig_StopSandstorm orig)
        {
            if (Main.dedServ && !Sandstorm.Happening && Sandstorm.TimeLeft <= 0.0)
                return;

            orig();
        }

        public override void OnWorldLoad()
        {
            _lastRainWorldSyncTick = uint.MaxValue;
        }

        public override void ClearWorld()
        {
            _lastRainWorldSyncTick = uint.MaxValue;
        }

        public override void Unload()
        {
            if (_hookedStopSandstorm)
            {
                On_Sandstorm.StopSandstorm -= OnStopSandstorm;
                _hookedStopSandstorm = false;
            }

            _lastRainWorldSyncTick = uint.MaxValue;
            _cryogenPatches = 0;
            _hookedStartRain = false;
            _hookedStopRain = false;
            _calamityHuntLoadFixes = 0;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using RoR2;
using UnityEngine;
using UnityEngine.Networking;

namespace RitualTrialDiagnostics
{
    // Observes existing calls only. Does not retry spawns, consume RNG, or alter results.
    [BepInPlugin(Id, "Ritual Trial Diagnostics", "0.1.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Id = "local.RitualTrialDiagnostics";
        private Harmony harmony;
        private static ManualLogSource log;
        private static readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        [ThreadStatic] private static Frame current;
        private static readonly MethodInfo SpawnMethod = AccessTools.Method(typeof(DirectorCore), "TrySpawnObject");
        private static readonly MethodInfo PositionMethod = AccessTools.Method(typeof(DirectorCore), "TryGetSpawnPosition");
        private static readonly MethodInfo MasterMethod = AccessTools.Method(typeof(MasterSummon), "Perform");

        private void Awake()
        {
            log = Logger;
            try
            {
                harmony = new Harmony(Id);
                harmony.Patch(SpawnMethod, prefix: Patch(nameof(SpawnBegin)), postfix: Patch(nameof(SpawnEnd)), finalizer: Patch(nameof(SpawnFinally)));
                harmony.Patch(PositionMethod, postfix: Patch(nameof(PositionEnd)));
                harmony.Patch(MasterMethod, prefix: Patch(nameof(MasterBegin)), postfix: Patch(nameof(MasterEnd)));
                Stage.onStageStartGlobal += StageStart;
                Logger.LogInfo("Ready. Observes champrush spawn calls only; gameplay settings unchanged.");
            }
            catch (Exception error)
            {
                harmony?.UnpatchSelf();
                Logger.LogError("Diagnostics inactive: " + error);
            }
        }

        private static HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(Plugin).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static bool InArena() => NetworkServer.active && SceneInfo.instance && SceneInfo.instance.sceneDef && SceneInfo.instance.sceneDef.cachedName == "champrush";

        private static void StageStart(Stage stage)
        {
            counts.Clear();
            if (!InArena()) return;
            try
            {
                log.LogInfo("RTD_STAGE champrush " + TeamState(TeamIndex.Monster));
                foreach (var method in new[] { SpawnMethod, PositionMethod, MasterMethod })
                {
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null) continue;
                    foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers))
                        log.LogInfo($"RTD_PATCH target={method.DeclaringType.FullName}.{method.Name}; owner={patch.owner}; method={patch.PatchMethod.DeclaringType.FullName}.{patch.PatchMethod.Name}");
                }
            }
            catch (Exception e) { log.LogWarning("RTD stage observation failed: " + e.Message); }
        }

        private static string TeamState(TeamIndex team)
        {
            var def = TeamCatalog.GetTeamDef(team);
            return $"team={team}; members={TeamComponent.GetTeamMembers(team).Count}; cap={def?.softCharacterLimit}";
        }

        private static void SpawnBegin(DirectorSpawnRequest directorSpawnRequest, out Frame __state)
        {
            __state = null;
            if (!InArena() || directorSpawnRequest == null || !(directorSpawnRequest.spawnCard is CharacterSpawnCard)) return;
            __state = new Frame { Previous = current, Request = directorSpawnRequest };
            current = __state;
        }

        private static void PositionEnd(DirectorSpawnRequest directorSpawnRequest, bool __result)
        {
            if (current != null && ReferenceEquals(current.Request, directorSpawnRequest)) current.Position = __result;
        }

        private static void MasterBegin(MasterSummon __instance)
        {
            if (current == null) return;
            try
            {
                var team = __instance.teamIndexOverride ?? (__instance.summonerBodyObject ? TeamComponent.GetObjectTeam(__instance.summonerBodyObject) : TeamIndex.None);
                current.MasterEntered = true;
                current.Master = $"prefab={__instance.masterPrefab?.name}; {TeamState(team)}; ignoreCap={__instance.ignoreTeamMemberLimit}";
            }
            catch (Exception e) { current.Master = "observation-error=" + e.Message; }
        }

        private static void MasterEnd(CharacterMaster __result)
        {
            if (current != null) current.MasterResult = __result ? "success" : "null";
        }

        private static void SpawnEnd(GameObject __result, Frame __state)
        {
            if (__state == null) return;
            try
            {
                var request = __state.Request;
                string key = request.spawnCard.name + ":" + (__result ? "success" : "failure");
                counts.TryGetValue(key, out int count);
                counts[key] = count + 1;
                if (count >= 5) return;
                var placement = request.placementRule;
                log.LogInfo($"RTD_SPAWN card={request.spawnCard.name}; result={(__result ? "success" : "null")}; placement={placement.placementMode}; target={placement.targetPosition}; positionResult={(__state.Position.HasValue ? __state.Position.ToString() : "not-observed")}; masterEntered={__state.MasterEntered}; masterResult={__state.MasterResult ?? "not-observed"}; {__state.Master ?? "no-master-observation"}");
            }
            catch (Exception e) { log.LogWarning("RTD spawn observation failed: " + e.Message); }
        }

        // No exception parameter/return: this finalizer does not suppress game exceptions.
        private static void SpawnFinally(Frame __state)
        {
            if (__state != null && ReferenceEquals(current, __state)) current = __state.Previous;
        }

        private void OnDestroy()
        {
            Stage.onStageStartGlobal -= StageStart;
            harmony?.UnpatchSelf();
        }

        private sealed class Frame
        {
            internal Frame Previous;
            internal DirectorSpawnRequest Request;
            internal bool? Position;
            internal bool MasterEntered;
            internal string Master;
            internal string MasterResult;
        }
    }
}

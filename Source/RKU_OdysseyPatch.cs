using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RKU_OdysseyPatch
{
    [StaticConstructorOnStartup]
    public static class PatchMain
    {
        static PatchMain()
        {
            var harmony = new Harmony("custom.rku.odysseypatch");

            try
            {
                // 1. 修復最終戰 500 人波次誤刷在地面主基地的 Bug
                Type finalRaidType = AccessTools.TypeByName("RatkinUnderground.RKU_IncidentWorker_FinalRaid");
                if (finalRaidType != null)
                {
                    MethodInfo tryExecute = AccessTools.Method(finalRaidType, "TryExecuteWorker");
                    if (tryExecute != null)
                    {
                        harmony.Patch(tryExecute, prefix: new HarmonyMethod(typeof(PatchMain), nameof(FinalRaid_Prefix)));
                    }
                }

                // 2. 修復點：直接修補宣告虛擬方法的基底類別 MapParent，避免未覆寫子類導致 Harmony 啟動紅字
                MethodInfo shouldRemove = AccessTools.Method(
                    typeof(MapParent),
                    nameof(MapParent.ShouldRemoveMapNow),
                    new Type[] { typeof(bool).MakeByRefType() }
                );
                if (shouldRemove != null)
                {
                    harmony.Patch(shouldRemove, postfix: new HarmonyMethod(typeof(PatchMain), nameof(MapParent_ShouldRemove_Postfix)));
                }

                Log.Message("[RKU_OdysseyPatch] 逆重飛船相容性補丁已成功載入。");
                
                var cacheGet = AccessTools.Method(AccessTools.TypeByName("NewRatkin.GeneDrawScaleCache"), "Get");
                if (cacheGet != null)
                    harmony.Patch(cacheGet,
                        prefix: new HarmonyMethod(typeof(PatchMain), nameof(LockCache)),
                        finalizer: new HarmonyMethod(typeof(PatchMain), nameof(UnlockCache)));

            }
            catch (Exception ex)
            {
                Log.Error($"[RKU_OdysseyPatch] 初始化發生異常: {ex}");
            }
        }

        // 檢查該地圖上是否有逆重引擎
        public static bool HasGravship(Map map)
        {
            if (map == null || map.listerBuildings == null) return false;
            return map.listerBuildings.allBuildingsColonist.Any(b => b.def != null && b.def.defName.Contains("GravEngine"));
        }

        // 判斷該 MapParent 是否屬於 Ratkin Underground+ 的任務地點（涵蓋自訂 RKU_MapParent 與原版 Site 據點）
        public static bool IsRKUMapParent(MapParent parent)
        {
            if (parent == null) return false;
            if (parent.GetType().Name.Contains("RKU")) return true;
            if (parent is Site site && site.parts != null && site.parts.Any(p => p.def != null && p.def.defName.StartsWith("RKU_")))
                return true;
            return false;
        }

        // 攔截最終戰事件：優先鎖定逆重飛船所在的地圖
        public static void FinalRaid_Prefix(IncidentParms parms)
        {
            if (parms == null) return;
            Map currentTarget = parms.target as Map;

            // 如果目前目標地圖沒有飛船，則尋找全圖中有飛船的那張地圖
            if (currentTarget == null || !HasGravship(currentTarget))
            {
                Map gravMap = Find.Maps.FirstOrDefault(m => HasGravship(m));
                if (gravMap != null)
                {
                    parms.target = gravMap;
                }
            }
        }

        // 只要飛船還停在 RKU 任務地圖上，就不允許自動刪除地圖
        public static void MapParent_ShouldRemove_Postfix(MapParent __instance, ref bool __result, ref bool alsoRemoveWorldObject)
        {
            if (!__result) return;

            if (IsRKUMapParent(__instance) && __instance.Map != null && HasGravship(__instance.Map))
            {
                __result = false;
                alsoRemoveWorldObject = false;
            }
        }
        static readonly object _cacheLock = new object();
        public static void LockCache() => System.Threading.Monitor.Enter(_cacheLock);
        public static void UnlockCache() { if (System.Threading.Monitor.IsEntered(_cacheLock)) System.Threading.Monitor.Exit(_cacheLock); }
    }

    // 地圖監聽組件：自動偵測飛船空降 RKU 任務地圖後的敵人全滅狀態，並補發勝利信號
    public class MapComponent_RKUGravshipHelper : MapComponent
    {
        private bool signalSent = false;

        public MapComponent_RKUGravshipHelper(Map map) : base(map) { }

        public override void MapComponentTick()
        {
            base.MapComponentTick();

            // 每 250 ticks (約 4 秒) 檢查一次，幾乎零效能消耗
            if (signalSent || map == null || map.IsPlayerHome || map.Parent == null || Find.TickManager.TicksGame % 250 != 0)
                return;

            // 修正點：同時支援 RKU_MapParent 與 RKU_ 開頭的 Site 據點（如農田基地、城堡等）
            if (!PatchMain.IsRKUMapParent(map.Parent))
                return;

            if (!PatchMain.HasGravship(map))
                return;

            // 確認場上已無任何敵對單位或敵對砲塔
            if (!GenHostility.AnyHostileActiveThreatToPlayer(map))
            {
                if (map.Parent.questTags != null && map.Parent.questTags.Count > 0)
                {
                    QuestUtility.SendQuestTargetSignals(map.Parent.questTags, "AllEnemiesDefeated", map.Parent.Named("SUBJECT"));
                    signalSent = true;
                    Log.Message("[RKU_OdysseyPatch] 偵測到飛船任務地圖敵軍全滅，已自動發送 AllEnemiesDefeated 結算信號。");
                }
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref signalSent, "rkuGravshipSignalSent", false);
        }
    }
}

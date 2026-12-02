using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using CasselGames;
using CasselGames.Audio;
using CasselGames.Data;
using CasselGames.UI;
using HarmonyLib;
using I2.Loc;
using RatopiaCoop.Sync;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Utility.UI;

namespace RatopiaCoop.Patches
{
    /// <summary>
    /// Adds a dedicated "Co-op Skin" button to the Main Menu (TitleUI) that opens
    /// Ratopia's native Playable Character Customizer for both Host and Client.
    /// </summary>
    [HarmonyPatch]
    public static class TitleSkinPatches
    {
        private const string SkinButtonName = "Btn_CoopSkin";
        private const int CustomTitleActionId = 777;

        private static bool _isCoopSkinPickerMode = false;
        private static TitleUI? _activeTitleUI;
        private static StartSettingsUI? _activeStartSettingsUI;
        private static GameObject? _skinButtonObj;
        private static readonly Dictionary<int, float> _vanillaSlotYByInstanceId = new Dictionary<int, float>();

        private static readonly FieldInfo? _startSettingsField = AccessTools.Field(typeof(MainUI), "_startSettingsUI");
        private static readonly FieldInfo? _contentsField = AccessTools.Field(typeof(StartSettingsUI), "_contentsUI");
        private static readonly FieldInfo? _kingdomField = AccessTools.Field(typeof(StartSettingsUI), "_kingdomUI");
        private static readonly FieldInfo? _playableField = AccessTools.Field(typeof(StartSettingsUI), "_playableUI");
        private static readonly FieldInfo? _settlementField = AccessTools.Field(typeof(StartSettingsUI), "_settlementUI");
        private static readonly FieldInfo? _levelField = AccessTools.Field(typeof(StartSettingsUI), "_levelUI");
        private static readonly FieldInfo? _levelDetailField = AccessTools.Field(typeof(StartSettingsUI), "_levelDetailUI");
        private static readonly FieldInfo? _customField = AccessTools.Field(typeof(StartSettingsUI), "_customUI");
        private static readonly FieldInfo? _customDetailField = AccessTools.Field(typeof(StartSettingsUI), "_customDetailUI");
        private static readonly FieldInfo? _noticeField = AccessTools.Field(typeof(StartSettingsUI), "_noticeUI");
        private static readonly FieldInfo? _fadePanelField = AccessTools.Field(typeof(StartSettingsUI), "_fadePanel");
        private static readonly FieldInfo? _dataField = AccessTools.Field(typeof(StartSettingsUI), "_data");
        private static readonly FieldInfo? _focusListField = AccessTools.Field(typeof(StartSettingsUI), "_list");
        private static readonly FieldInfo? _titleActionField = AccessTools.Field(typeof(TitleSlotUI), "_typeTitleAction");
        private static readonly MethodInfo? _playableSetDataMethod = AccessTools.Method(
            typeof(StartSettingsPlayableUI), "SetData", new[] { typeof(StartSettingsData), typeof(bool) });

        private static string GetCoopSkinButtonLabel()
        {
            string lang = LocalizationManager.CurrentLanguage ?? string.Empty;
            string code = LocalizationManager.CurrentLanguageCode ?? string.Empty;
            if (lang.IndexOf("Russian", StringComparison.OrdinalIgnoreCase) >= 0 ||
                code.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
            {
                return "Скин (Co-op)";
            }
            return "Co-op Skin";
        }

        private static void UpdateButtonLabel(GameObject? btnObj)
        {
            if (btnObj == null) return;
            var tmp = btnObj.GetComponentInChildren<TextMeshProUGUI>(true);
            if (tmp != null)
            {
                tmp.text = GetCoopSkinButtonLabel();
            }
        }

        [HarmonyPatch(typeof(TitleUI), "Initialize")]
        [HarmonyPrefix]
        public static void TitleUI_Initialize_Prefix(TitleUI __instance)
        {
            _isCoopSkinPickerMode = false;
            _activeTitleUI = null;
            _activeStartSettingsUI = null;
            _vanillaSlotYByInstanceId.Clear();

            try
            {
                var layoutUI = __instance.GetComponentInChildren<VerticalLayoutUI>(true);
                if (layoutUI == null) return;

                // Record original vanilla button Y positions before adding our cloned button
                TitleSlotUI[] initialSlots = layoutUI.GetComponentsInChildren<TitleSlotUI>(true);
                for (int i = 0; i < initialSlots.Length; i++)
                {
                    if (initialSlots[i] == null) continue;
                    if (initialSlots[i].gameObject.name == SkinButtonName) continue;
                    if (LayoutUIUtility.GetFirstLayoutParent(initialSlots[i].transform) != (ILayout)layoutUI) continue;

                    var rt = initialSlots[i].GetComponent<RectTransform>();
                    if (rt != null)
                    {
                        _vanillaSlotYByInstanceId[initialSlots[i].gameObject.GetInstanceID()] = rt.anchoredPosition.y;
                    }
                }

                Transform? existing = null;
                for (int i = 0; i < initialSlots.Length; i++)
                {
                    if (initialSlots[i] != null && initialSlots[i].gameObject.name == SkinButtonName)
                    {
                        existing = initialSlots[i].transform;
                        break;
                    }
                }
                if (existing != null)
                {
                    _skinButtonObj = existing.gameObject;
                    UpdateButtonLabel(existing.gameObject);
                    return;
                }

                TitleSlotUI? templateSlot = null;
                for (int i = 0; i < initialSlots.Length; i++)
                {
                    if (initialSlots[i] == null) continue;
                    if (LayoutUIUtility.GetFirstLayoutParent(initialSlots[i].transform) != (ILayout)layoutUI) continue;

                    if (initialSlots[i].TypeTitleAction == TypeTitleAction.Load)
                    {
                        templateSlot = initialSlots[i];
                        break;
                    }
                    if (templateSlot == null && initialSlots[i].TypeTitleAction == TypeTitleAction.GameStart)
                    {
                        templateSlot = initialSlots[i];
                    }
                }

                if (templateSlot == null)
                {
                    Plugin.Log.LogWarning("[TitleSkinPatches] Could not find template TitleSlotUI inside TitleUI._layoutUI.");
                    return;
                }

                GameObject clone = UnityEngine.Object.Instantiate(templateSlot.gameObject, templateSlot.transform.parent);
                clone.name = SkinButtonName;
                clone.transform.SetSiblingIndex(templateSlot.transform.GetSiblingIndex() + 1);

                Localize[] locs = clone.GetComponentsInChildren<Localize>(true);
                for (int i = 0; i < locs.Length; i++)
                {
                    UnityEngine.Object.Destroy(locs[i]);
                }

                TitleSlotUI? cloneSlot = clone.GetComponent<TitleSlotUI>();
                if (cloneSlot != null && _titleActionField != null)
                {
                    _titleActionField.SetValue(cloneSlot, (TypeTitleAction)CustomTitleActionId);
                }

                UpdateButtonLabel(clone);
                clone.SetActive(true);
                _skinButtonObj = clone;
                Plugin.Log.LogInfo($"[TitleSkinPatches] Added Co-op Skin button to Main Menu under '{clone.transform.parent.name}'.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[TitleSkinPatches] Error in TitleUI.Initialize Prefix: {ex}");
            }
        }

        [HarmonyPatch(typeof(TitleUI), "Show")]
        [HarmonyPostfix]
        public static void TitleUI_Show_Postfix(TitleUI __instance)
        {
            try
            {
                var layoutUI = __instance.GetComponentInChildren<VerticalLayoutUI>(true);
                if (layoutUI == null) return;

                if (_skinButtonObj != null)
                {
                    UpdateButtonLabel(_skinButtonObj);
                }

                RepositionTitleMenuButtons(layoutUI);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[TitleSkinPatches] TitleUI.Show layout adjustment warning: {ex.Message}");
            }
        }

        private static void RepositionTitleMenuButtons(VerticalLayoutUI layoutUI)
        {
            Transform container = (_skinButtonObj != null && _skinButtonObj.transform.parent != null)
                ? _skinButtonObj.transform.parent
                : layoutUI.transform;

            var containerVlg = container.GetComponent<VerticalLayoutGroup>();
            if (containerVlg != null && containerVlg.enabled)
            {
                var containerRect = container.GetComponent<RectTransform>();
                if (containerRect != null) LayoutRebuilder.ForceRebuildLayoutImmediate(containerRect);
                Plugin.Log.LogInfo($"[TitleSkinPatches] VerticalLayoutGroup active on '{container.name}', rebuilt layout.");
                return;
            }

            // Collect active vertical menu slot buttons in hierarchy order (excluding _inputSlotUI row)
            var activeSlots = new List<RectTransform>();

            float topY = float.NegativeInfinity;
            float bottomY = float.PositiveInfinity;
            int origCount = 0;

            for (int i = 0; i < container.childCount; i++)
            {
                Transform child = container.GetChild(i);
                if (child == null || !child.gameObject.activeSelf) continue;

                var slot = child.GetComponent<TitleSlotUI>();
                if (slot == null) continue;

                var rt = child.GetComponent<RectTransform>();
                if (rt == null) continue;

                activeSlots.Add(rt);

                if (child.gameObject.name != SkinButtonName &&
                    _vanillaSlotYByInstanceId.TryGetValue(child.gameObject.GetInstanceID(), out float vanillaY))
                {
                    if (vanillaY > topY) topY = vanillaY;
                    if (vanillaY < bottomY) bottomY = vanillaY;
                    origCount++;
                }
            }

            if (activeSlots.Count < 2 || origCount < 2 || float.IsInfinity(topY) || float.IsInfinity(bottomY))
            {
                Plugin.Log.LogWarning($"[TitleSkinPatches] Skipping layout: activeSlots={activeSlots.Count}, origCount={origCount}, container='{container.name}'.");
                return;
            }

            for (int i = 0; i < activeSlots.Count; i++)
            {
                float t = (float)i / (activeSlots.Count - 1);
                float y = Mathf.Lerp(topY, bottomY, t);
                Vector2 pos = activeSlots[i].anchoredPosition;
                activeSlots[i].anchoredPosition = new Vector2(pos.x, y);
            }

            Plugin.Log.LogInfo($"[TitleSkinPatches] Repositioned {activeSlots.Count} TitleUI buttons evenly from Y={topY:F1} to Y={bottomY:F1}.");
        }

        [HarmonyPatch(typeof(TitleUI), "OnTitleActionEvent")]
        [HarmonyPrefix]
        public static bool TitleUI_OnTitleActionEvent_Prefix(TitleUI __instance, TypeTitleAction typeTitleAction)
        {
            if ((int)typeTitleAction != CustomTitleActionId)
                return true;

            try
            {
                AudioController.PlayUIOneShot("SFX_UI_Interaction");
                MainUI? mainUI = __instance.GetComponentInParent<MainUI>();
                StartSettingsUI? startSettingsUI = mainUI != null ? _startSettingsField?.GetValue(mainUI) as StartSettingsUI : null;

                if (mainUI == null || startSettingsUI == null)
                {
                    Plugin.Log.LogWarning("[TitleSkinPatches] MainUI or StartSettingsUI unavailable.");
                    return false;
                }

                mainUI.StartCoroutine(OpenCoopSkinEditorRoutine(mainUI, __instance, startSettingsUI));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[TitleSkinPatches] Error opening Co-op Skin Editor: {ex}");
            }

            return false;
        }

        private static IEnumerator OpenCoopSkinEditorRoutine(MainUI mainUI, TitleUI titleUI, StartSettingsUI startSettingsUI)
        {
            if (Camera.main != null)
            {
                startSettingsUI.SetCamera(Camera.main);
            }

            // Ensure StartSettingsUI.Start() runs at least once before configuring _playableUI
            if (_playableField?.GetValue(startSettingsUI) == null)
            {
                startSettingsUI.gameObject.SetActive(true);
                yield return null;
            }

            StartSettingsPlayableUI? playableUI = _playableField?.GetValue(startSettingsUI) as StartSettingsPlayableUI;
            StartSettingsContentsUI? contentsUI = _contentsField?.GetValue(startSettingsUI) as StartSettingsContentsUI;
            GameObject? fadePanel = _fadePanelField?.GetValue(startSettingsUI) as GameObject;

            if (playableUI == null || StartSettingsManager.Instance == null)
            {
                Plugin.Log.LogWarning("[TitleSkinPatches] StartSettingsPlayableUI or StartSettingsManager not ready.");
                startSettingsUI.gameObject.SetActive(false);
                yield break;
            }

            _isCoopSkinPickerMode = true;
            _activeTitleUI = titleUI;
            _activeStartSettingsUI = startSettingsUI;

            titleUI.Hide();
            startSettingsUI.gameObject.SetActive(true);

            SetSubComponentActive(_kingdomField?.GetValue(startSettingsUI) as Component, false);
            SetSubComponentActive(_settlementField?.GetValue(startSettingsUI) as Component, false);
            SetSubComponentActive(_levelField?.GetValue(startSettingsUI) as Component, false);
            SetSubComponentActive(_levelDetailField?.GetValue(startSettingsUI) as Component, false);
            SetSubComponentActive(_customField?.GetValue(startSettingsUI) as Component, false);
            SetSubComponentActive(_customDetailField?.GetValue(startSettingsUI) as Component, false);
            SetSubComponentActive(_noticeField?.GetValue(startSettingsUI) as Component, false);

            if (contentsUI != null)
            {
                contentsUI.gameObject.SetActive(false);
            }
            if (fadePanel != null)
            {
                fadePanel.SetActive(true);
            }

            StartSettingsData data = StartSettingsManager.Instance.CreateStartSettingsData();
            string savedSkinJson = QueenSyncManager.Instance != null ? QueenSyncManager.Instance.LocalSkinJson : string.Empty;
            if (!string.IsNullOrEmpty(savedSkinJson))
            {
                try
                {
                    StartSettingsPlayableData customPlayable = data.PlayableData;
                    customPlayable.FromJson(savedSkinJson);
                    customPlayable.SetAsset(StartSettingsManager.Instance.GetAsset());
                    data.SetPlayableData(customPlayable);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[TitleSkinPatches] Failed to parse saved Co-op skin JSON, using default: {ex.Message}");
                }
            }

            _dataField?.SetValue(startSettingsUI, data);
            _playableSetDataMethod?.Invoke(playableUI, new object[] { data, false });
            playableUI.Show();
            playableUI.SetFocus();
        }

        private static void SetSubComponentActive(Component? comp, bool active)
        {
            if (comp != null && comp.gameObject != null)
            {
                comp.gameObject.SetActive(active);
            }
        }

        [HarmonyPatch(typeof(StartSettingsUI), "OnDataSubmitedEvent", typeof(StartSettingsData), typeof(TypeStartSettingsCategory))]
        [HarmonyPostfix]
        public static void StartSettingsUI_OnDataSubmitedEvent_Postfix(StartSettingsData data, TypeStartSettingsCategory category)
        {
            if (category != TypeStartSettingsCategory.Playable) return;

            try
            {
                string json = data.PlayableData.ToJson();
                if (!string.IsNullOrEmpty(json))
                {
                    QueenSyncManager.Instance?.SetLocalSkinJson(json);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[TitleSkinPatches] Failed saving PlayableData JSON: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(StartSettingsUI), "CallInput")]
        [HarmonyPrefix]
        public static bool StartSettingsUI_CallInput_Prefix(StartSettingsUI __instance)
        {
            if (!_isCoopSkinPickerMode) return true;

            try
            {
                if (__instance.PopupUI != null && __instance.PopupUI.activeSelf)
                    return true;

                var list = _focusListField?.GetValue(__instance) as IList;
                if (list == null || list.Count == 0)
                {
                    // Swallow input while _playableUI close animation runs so hidden _contentsUI is never triggered
                    return false;
                }
            }
            catch { }

            return true;
        }

        [HarmonyPatch(typeof(StartSettingsPlayableUI), "OnClosedEvent")]
        [HarmonyPostfix]
        public static void StartSettingsPlayableUI_OnClosedEvent_Postfix(StartSettingsPlayableUI __instance)
        {
            if (!_isCoopSkinPickerMode) return;

            try
            {
                _isCoopSkinPickerMode = false;

                if (_activeStartSettingsUI != null)
                {
                    var contentsUI = _contentsField?.GetValue(_activeStartSettingsUI) as StartSettingsContentsUI;
                    if (contentsUI != null) contentsUI.gameObject.SetActive(true);

                    var fadePanel = _fadePanelField?.GetValue(_activeStartSettingsUI) as GameObject;
                    if (fadePanel != null) fadePanel.SetActive(false);

                    _activeStartSettingsUI.gameObject.SetActive(false);
                }

                _activeTitleUI?.Show();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[TitleSkinPatches] Error restoring Main Menu after skin picker close: {ex}");
            }
            finally
            {
                _activeStartSettingsUI = null;
                _activeTitleUI = null;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using MGSC;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Quasimorph.Companion
{
    internal sealed class ProcessRow<T> where T : class
    {
        public GameObject Root;
        public T Comp;
    }

    internal static class SpaceUi
    {
        public static void DisableLogic(GameObject root, params string[] extraKeepTypes)
        {
            if (root == null) return;
            var keep = new HashSet<string>(extraKeepTypes ?? new string[0]);
            keep.Add("ResizableVerticalLayoutGroup");
            keep.Add("LocalizableLabel");
            var comps = root.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                var t = c.GetType();
                if (t.Namespace != "MGSC") continue;
                if (keep.Contains(t.Name)) continue;
                try { c.enabled = false; } catch { }
            }
        }

        public static void DisableButtons(GameObject root)
        {
            if (root == null) return;
            var comps = root.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                var n = c.GetType().Name;
                if (n == "CommonButton" || n == "ButtonHighlighter" || n == "CommonHover"
                    || n == "ItemTooltipHandler" || n == "HintTooltipHandler" || n == "MercenaryTooltipHandler"
                    || n == "VerticalScrollRectWrapper")
                {
                    try { c.enabled = false; } catch { }
                }
            }
        }

        public static T EnsureRow<T>(List<T> list, Func<T> create, int index) where T : class
        {
            while (list.Count <= index)
            {
                var item = create();
                if (item == null) return null;
                list.Add(item);
            }
            return list[index];
        }

        public static void HideRow(GameObject go)
        {
            if (go != null && go.activeSelf) go.SetActive(false);
        }
    }

    // ------------------------------------------------------------------ space.processes

    public sealed class SpaceProcessesElement : ICompanionElement
    {
        const float RowHeight = 24f;

        GameObject _source;
        RectTransform _window;
        RectTransform _rowsContent;
        GameObject _prodTemplate, _trainTemplate, _projectTemplate, _emptyTemplate;
        readonly List<ProcessRow<ItemProductionPanel>> _prodRows = new List<ProcessRow<ItemProductionPanel>>();
        readonly List<ProcessRow<MagnumTrainedMercPanel>> _trainRows = new List<ProcessRow<MagnumTrainedMercPanel>>();
        readonly List<ProcessRow<MagnumProjectPanel>> _projectRows = new List<ProcessRow<MagnumProjectPanel>>();
        GameObject _emptyRow;
#if THOR_DEBUG
        string _dbgLast = string.Empty;
#endif

        public RectTransform Build(Transform parent, Vector2 size)
        {
            _source = CompanionUi.ClonePrefab("UI/Space/MagnumProductionWindow");
            if (_source == null) throw new Exception("Prefab resource 'UI/Space/MagnumProductionWindow' was not found.");
            var win = CompanionUi.FindDeep(_source.transform, "Window");
            if (win == null) throw new Exception("MagnumProductionWindow Window child missing.");
            _window = (RectTransform)win;
            _window.SetParent(parent, false);
            CompanionUi.Stretch(_window);
            CompanionUi.ApplyCaption(_window, "SHIP PROCESSES");
            var cb = CompanionUi.FindDeep(_window, "CaptionBlock") as RectTransform;
            if (cb != null)
            {
                cb.anchorMin = new Vector2(0f, 1f);
                cb.anchorMax = new Vector2(1f, 1f);
                cb.pivot = new Vector2(0.5f, 1f);
                cb.anchoredPosition = new Vector2(0f, 2f);
                cb.sizeDelta = new Vector2(0f, 18f);
            }
            CompanionUi.HideDeep(_window, "CommonScrollBar");

            var content = CompanionUi.FindDeep(_window, "Content") as RectTransform;
            if (content == null) throw new Exception("MagnumProductionWindow Content child missing.");
            content.anchorMin = Vector2.zero;
            content.anchorMax = Vector2.one;
            content.pivot = new Vector2(0.5f, 0.5f);
            content.offsetMin = new Vector2(10f, 8f);
            content.offsetMax = new Vector2(-10f, -26f);
            var sv = CompanionUi.FindDeep(content, "Scroll View") as RectTransform;
            if (sv == null) throw new Exception("MagnumProductionWindow Scroll View missing.");
            CompanionUi.Stretch(sv);
            var scroll = sv.GetComponent<ScrollRect>();
            if (scroll != null) scroll.enabled = false;
            var vp = CompanionUi.FindDeep(sv, "Viewport");
            if (vp == null) throw new Exception("MagnumProductionWindow Viewport missing.");
            _rowsContent = CompanionUi.FindDeep(vp, "Content") as RectTransform;
            if (_rowsContent == null) throw new Exception("MagnumProductionWindow rows Content missing.");
            _rowsContent.anchorMin = new Vector2(0f, 1f);
            _rowsContent.anchorMax = new Vector2(1f, 1f);
            _rowsContent.pivot = new Vector2(0.5f, 1f);
            _rowsContent.anchoredPosition = Vector2.zero;

            _prodTemplate = LoadPoolRow("UI/Space/MagnumProductionWindow", "ItemProductionPanelPool", "ItemProductionPanel");
            _trainTemplate = LoadPoolRow("UI/Space/MagnumTrainingMercenariesWindow", "MagnumTrainedMercPanelsPool", "MagnumTrainedMercPanel");
            _projectTemplate = LoadPoolRow("UI/Space/MagnumProjectsWindow", "MagnumProjectPanelsPool", "MagnumProjectPanel");
            _emptyTemplate = LoadEmptyRow();
            if (_prodTemplate == null || _trainTemplate == null || _projectTemplate == null)
                throw new Exception("One of the game's ship process row templates is missing (production/training/project Pool.prefab).");
            return _window;
        }

        static GameObject LoadPoolRow(string resource, string poolName, string fallbackChild)
        {
            try
            {
                var prefab = CustomResources.Load(resource) as GameObject;
                if (prefab == null) return null;
                var poolTf = CompanionUi.FindDeep(prefab.transform, poolName);
                if (poolTf == null) return null;
                var pool = poolTf.GetComponent<Pool>();
                GameObject rowPrefab = pool != null ? pool.prefab : null;
                if (rowPrefab == null)
                {
                    var child = CompanionUi.FindDeep(poolTf, fallbackChild);
                    if (child != null) rowPrefab = child.gameObject;
                }
                if (rowPrefab == null) return null;
                var clone = CompanionUi.InstantiatePrefab(rowPrefab);
                if (clone != null) clone.SetActive(false);
                return clone;
            }
            catch { return null; }
        }

        static GameObject LoadEmptyRow()
        {
            try
            {
                var prefab = CustomResources.Load("UI/Space/MagnumTrainingMercenariesWindow") as GameObject;
                if (prefab == null) return null;
                var child = CompanionUi.FindDeep(prefab.transform, "EmptyProjectPanel");
                if (child == null) return null;
                var clone = CompanionUi.InstantiatePrefab(child.gameObject);
                if (clone == null) return null;
                var lbl = clone.GetComponentInChildren<LocalizableLabel>(true);
                if (lbl != null) { lbl.enabled = false; CompanionUi.SetField(lbl, "_label", "NO ACTIVE SHIP PROCESSES"); }
                var tmp = clone.GetComponentInChildren<TextMeshProUGUI>(true);
                if (tmp != null) tmp.text = "NO ACTIVE SHIP PROCESSES";
                SpaceUi.DisableButtons(clone);
                clone.SetActive(false);
                return clone;
            }
            catch { return null; }
        }

        ProcessRow<T> CreateRow<T>(GameObject template, Func<GameObject, T> bind) where T : class
        {
            if (template == null) throw new Exception("Row template is missing.");
            var go = UnityEngine.Object.Instantiate(template, _rowsContent, false) as GameObject;
            if (go == null) throw new Exception("Could not clone row template.");
            go.name = "ProcessRow";
            SpaceUi.DisableLogic(go);
            SpaceUi.DisableButtons(go);
            go.SetActive(false);
            return new ProcessRow<T> { Root = go, Comp = bind(go) };
        }

        static void PrepareRowBadges(GameObject row)
        {
            CompanionUi.HideDeep(row.transform, "CancelButton");
            CompanionUi.HideDeep(row.transform, "CancelBg");
            CompanionUi.HideDeep(row.transform, "HoverBorder");
            CompanionUi.HideDeep(row.transform, "CloseButtonBig");
            SpaceUi.DisableButtons(row);
        }

        public void Activate(CompanionContext ctx) { }

        public void Update(CompanionContext ctx)
        {
            int prodN = 0, trainN = 0, projN = 0;
            var cargo = ctx.Get<MagnumCargo>();
            var spaceTime = ctx.Get<SpaceTime>();
            var progression = ctx.Get<MagnumProgression>();
            DateTime now = spaceTime != null ? spaceTime.Time : DateTime.Now;
            int maxQueue = progression != null ? Mathf.Max(0, (int)progression.ProdlineQueueCount) : 0;

            if (cargo != null && cargo.ItemProduceOrders != null)
            {
                var lines = new List<int>(cargo.ItemProduceOrders.Keys);
                lines.Sort();
                foreach (int line in lines)
                {
                    List<ProduceOrder> orders;
                    if (!cargo.ItemProduceOrders.TryGetValue(line, out orders) || orders == null || orders.Count == 0)
                        continue;
                    var row = SpaceUi.EnsureRow(_prodRows, () =>
                    {
                        return CreateRow(_prodTemplate, go =>
                        {
                            var p = go.GetComponentInChildren<ItemProductionPanel>(true);
                            if (p == null) throw new Exception("ItemProductionPanel component missing on row template.");
                            return p;
                        });
                    }, prodN);
                    if (row == null || row.Comp == null) continue;
                    row.Comp.Initialize(line, orders, maxQueue, now);
                    PrepareRowBadges(row.Root);
                    row.Root.SetActive(true);
                    prodN++;
                }
            }
            for (int i = prodN; i < _prodRows.Count; i++) SpaceUi.HideRow(_prodRows[i].Root);

            var mercs = ctx.Get<Mercenaries>();
            if (mercs != null && mercs.Values != null)
            {
                foreach (var merc in mercs.Values)
                {
                    if (merc == null || merc.State != MercenaryState.Training) continue;
                    var row = SpaceUi.EnsureRow(_trainRows, () =>
                    {
                        return CreateRow(_trainTemplate, go =>
                        {
                            var p = go.GetComponentInChildren<MagnumTrainedMercPanel>(true);
                            if (p == null) throw new Exception("MagnumTrainedMercPanel component missing on row template.");
                            return p;
                        });
                    }, trainN);
                    if (row == null || row.Comp == null) continue;
                    row.Comp.Initialize(spaceTime, merc);
                    PrepareRowBadges(row.Root);
                    row.Root.SetActive(true);
                    trainN++;
                }
            }
            for (int i = trainN; i < _trainRows.Count; i++) SpaceUi.HideRow(_trainRows[i].Root);

            var projects = ctx.Get<MagnumProjects>();
            if (projects != null && projects.Values != null)
            {
                foreach (var project in projects.Values)
                {
                    if (project == null || !project.IsInDevelopment) continue;
                    var row = SpaceUi.EnsureRow(_projectRows, () =>
                    {
                        return CreateRow(_projectTemplate, go =>
                        {
                            var p = go.GetComponentInChildren<MagnumProjectPanel>(true);
                            if (p == null) throw new Exception("MagnumProjectPanel component missing on row template.");
                            return p;
                        });
                    }, projN);
                    if (row == null || row.Comp == null) continue;
                    if (!InitializeProjectRow(row.Comp, mercs, spaceTime, project)) continue;
                    PrepareRowBadges(row.Root);
                    row.Root.SetActive(true);
                    projN++;
                }
            }
            for (int i = projN; i < _projectRows.Count; i++) SpaceUi.HideRow(_projectRows[i].Root);

#if THOR_DEBUG
            // dev-only row fixtures for testing the other ship process row types without changing saves
            bool forceProcesses = false;
            try { forceProcesses = File.Exists(Path.Combine(Application.persistentDataPath, "force_processes.txt")); } catch { }
            if (forceProcesses && trainN == 0 && mercs != null && mercs.Values != null && spaceTime != null)
            {
                foreach (var m in mercs.Values)
                {
                    if (m == null || m.CreatureData == null || m.CreatureData.TalentPerk == null) continue;
                    try
                    {
                        var oldState = m.State; var oldStart = m.StateStartTime; var oldEnd = m.StateEndTime;
                        m.State = MercenaryState.Training;
                        m.StateStartTime = spaceTime.Time.AddHours(-1);
                        m.StateEndTime = spaceTime.Time.AddHours(3);
                        var row = SpaceUi.EnsureRow(_trainRows, () => CreateRow(_trainTemplate, go =>
                        {
                            var p = go.GetComponentInChildren<MagnumTrainedMercPanel>(true);
                            if (p == null) throw new Exception("MagnumTrainedMercPanel component missing on row template.");
                            return p;
                        }), trainN);
                        if (row != null && row.Comp != null)
                        {
                            row.Comp.Initialize(spaceTime, m);
                            PrepareRowBadges(row.Root);
                            row.Root.SetActive(true);
                            trainN++;
                        }
                        m.State = oldState; m.StateStartTime = oldStart; m.StateEndTime = oldEnd;
                        break;
                    }
                    catch (Exception ex)
                    {
                        CompanionDiagnostics.Log("force training row failed: " + ex.GetType().Name + ": " + ex.Message);
                        break;
                    }
                }
            }
            if (forceProcesses && projN == 0 && spaceTime != null && mercs != null)
            {
                try
                {
                    string weaponId = null;
                    foreach (var id in Data.Items.Ids)
                    {
                        try { if (Data.Items.GetSimpleRecord<WeaponRecord>(id) != null) { weaponId = id; break; } }
                        catch { }
                    }
                    if (weaponId != null)
                    {
                        var proj = new MagnumProject
                        {
                            ProjectType = MagnumProjectType.RangeWeapon,
                            DevelopId = weaponId,
                            StartTime = spaceTime.Time.AddHours(-1),
                            FinishTime = spaceTime.Time.AddHours(2),
                            IsInDevelopment = true,
                            ModificationsCount = 0
                        };
                        var row = SpaceUi.EnsureRow(_projectRows, () => CreateRow(_projectTemplate, go =>
                        {
                            var p = go.GetComponentInChildren<MagnumProjectPanel>(true);
                            if (p == null) throw new Exception("MagnumProjectPanel component missing on row template.");
                            return p;
                        }), projN);
                        if (row != null && row.Comp != null)
                        {
                            if (InitializeProjectRow(row.Comp, mercs, spaceTime, proj))
                            {
                                PrepareRowBadges(row.Root);
                                row.Root.SetActive(true);
                                projN++;
                            }
                        }
                    }
                    else CompanionDiagnostics.Log("force project row: no weapon record found");
                }
                catch (Exception ex)
                {
                    CompanionDiagnostics.Log("force project row failed: " + ex.GetType().Name + ": " + ex.Message);
                }
            }
#endif
            bool any = prodN + trainN + projN > 0;
            if (!any && _emptyRow == null && _emptyTemplate != null)
            {
                _emptyRow = UnityEngine.Object.Instantiate(_emptyTemplate, _rowsContent, false) as GameObject;
                if (_emptyRow != null) { _emptyRow.name = "EmptyProcessesRow"; _emptyRow.SetActive(false); }
            }
            if (_emptyRow != null)
            {
                if (_emptyRow.activeSelf != !any) _emptyRow.SetActive(!any);
            }
#if THOR_DEBUG
            string dbg = "space.processes cargo=" + (cargo != null) + " prodLines=" + (cargo != null && cargo.ItemProduceOrders != null ? cargo.ItemProduceOrders.Count : 0)
                + " mercs=" + (mercs != null && mercs.Values != null ? mercs.Values.Count : 0)
                + " projects=" + (projects != null && projects.Values != null ? projects.Values.Count : 0)
                + " -> prod=" + prodN + " train=" + trainN + " proj=" + projN
                + " rowsContent=" + _rowsContent.childCount + " empty=" + (_emptyRow != null && _emptyRow.activeSelf);
            if (dbg != _dbgLast) { _dbgLast = dbg; CompanionDiagnostics.Log(dbg); }
#endif
        }

        static bool InitializeProjectRow(MagnumProjectPanel panel, Mercenaries mercs, SpaceTime spaceTime, MagnumProject project)
        {
            switch (project.ProjectType)
            {
                case MagnumProjectType.RangeWeapon:
                case MagnumProjectType.MeleeWeapon:
                    panel.Initialize(Data.Items.GetSimpleRecord<WeaponRecord>(project.DevelopId));
                    break;
                case MagnumProjectType.Armor:
                    panel.Initialize(Data.Items.GetSimpleRecord<ArmorRecord>(project.DevelopId));
                    break;
                case MagnumProjectType.Helmet:
                    panel.Initialize(Data.Items.GetSimpleRecord<HelmetRecord>(project.DevelopId));
                    break;
                case MagnumProjectType.Leggings:
                    panel.Initialize(Data.Items.GetSimpleRecord<LeggingsRecord>(project.DevelopId));
                    break;
                case MagnumProjectType.Boots:
                    panel.Initialize(Data.Items.GetSimpleRecord<BootsRecord>(project.DevelopId));
                    break;
                case MagnumProjectType.Mercenary:
                    panel.Initialize(Data.MercenaryProfiles.GetRecord(project.DevelopId));
                    break;
                case MagnumProjectType.MercenaryClass:
                    panel.Initialize(Data.MercenaryClasses.GetRecord(project.DevelopId));
                    break;
                default:
                    return false;
            }
            panel.ConfigureProject(mercs, spaceTime, project);
            return true;
        }

        public void Deactivate() { }

        public void Dispose()
        {
            if (_window != null) UnityEngine.Object.Destroy(_window.gameObject);
            if (_source != null) UnityEngine.Object.Destroy(_source);
            if (_prodTemplate != null) UnityEngine.Object.Destroy(_prodTemplate);
            if (_trainTemplate != null) UnityEngine.Object.Destroy(_trainTemplate);
            if (_projectTemplate != null) UnityEngine.Object.Destroy(_projectTemplate);
            if (_emptyTemplate != null) UnityEngine.Object.Destroy(_emptyTemplate);
            _window = null; _source = null;
            _prodRows.Clear(); _trainRows.Clear(); _projectRows.Clear();
        }
    }

    // ------------------------------------------------------------------ space.mission

    public sealed class SpaceMissionElement : ICompanionElement, ICompanionTapTarget, ICompanionTapHint
    {
        sealed class MissionEntry
        {
            public Mission Mission;
            public Station Station;
            public GameObject Source;
            public RectTransform Info;
            public PrepareRaidScreen Screen;
            public TextMeshProUGUI Objectives;
            public LayoutElement Layout;
            public string BaseObjectives;
            public float Height;
        }

        GameObject _source;
        PrepareRaidScreen _screen;
        RectTransform _root;
        RectTransform _entriesRoot;
        GameObject _detailsBlock;
        TextMeshProUGUI _emptyLabel;
        TextMeshProUGUI _caption1, _caption2;
        bool _injected;
        MGSC.State _injectedState;
        string _signature = string.Empty;
        readonly List<MissionEntry> _entries = new List<MissionEntry>();
        float _panelW, _panelH;
        int _missionPage, _visibleCount;
#if THOR_DEBUG
        string _dbgLast = string.Empty;
#endif

        public RectTransform Build(Transform parent, Vector2 size)
        {
            _panelW = size.x; _panelH = size.y;
            _source = CompanionUi.ClonePrefab("UI/Space/PrepareRaidScreen");
            if (_source == null) throw new Exception("Prefab resource 'UI/Space/PrepareRaidScreen' was not found.");
            _screen = _source.GetComponent<PrepareRaidScreen>();
            if (_screen == null) throw new Exception("PrepareRaidScreen component missing on prefab clone.");
            _screen.enabled = false;
            _root = CompanionUi.FindDeep(_source.transform, "Background") as RectTransform;
            if (_root == null) throw new Exception("PrepareRaidScreen Background window missing.");
            _root.SetParent(parent, false);
            CompanionUi.Stretch(_root);
            CompanionUi.HideDeep(_root, "MercenaryBlock");
            CompanionUi.HideDeep(_root, "StartMissionButton");
            CompanionUi.HideDeep(_root, "PeaceVisitBlock");
            CompanionUi.HideDeep(_root, "CommonScrollBar");
            CompanionUi.HideDeep(_root, "SwapSideToDefenseButton");
            CompanionUi.HideDeep(_root, "SwapSideToAttackButton");
            CompanionUi.HideDeep(_root, "Scroll View");
            _detailsBlock = CompanionUi.FindDeep(_root, "DetailsBlock")?.gameObject;
            if (_detailsBlock != null) _detailsBlock.SetActive(false);
            var capRt = CompanionUi.FindDeep(_root, "CaptionBlock") as RectTransform;
            if (capRt != null)
            {
                capRt.anchorMin = new Vector2(0f, 1f);
                capRt.anchorMax = new Vector2(1f, 1f);
                capRt.pivot = new Vector2(0.5f, 1f);
                capRt.anchoredPosition = new Vector2(0f, 2f);
                capRt.sizeDelta = new Vector2(0f, 37f);
            }
            _caption1 = CompanionUi.Field<TextMeshProUGUI>(_screen, "_windowCaption");
            _caption2 = CompanionUi.Field<TextMeshProUGUI>(_screen, "_subHeaderText");
            var capBlockTf = CompanionUi.FindDeep(_root, "CaptionBlock");
            if (capBlockTf != null)
            {
                var c1 = CompanionUi.FindDeep(capBlockTf, "Caption1");
                var c2 = CompanionUi.FindDeep(capBlockTf, "Caption2");
                if (c1 != null && c1.GetComponent<TextMeshProUGUI>() != null) _caption1 = c1.GetComponent<TextMeshProUGUI>();
                if (c2 != null && c2.GetComponent<TextMeshProUGUI>() != null) _caption2 = c2.GetComponent<TextMeshProUGUI>();
            }
            if (_caption2 != null) { _caption2.text = ""; _caption2.gameObject.SetActive(false); }

            var listGo = new GameObject("MissionList", typeof(RectTransform));
            _entriesRoot = (RectTransform)listGo.transform;
            _entriesRoot.SetParent(_root, false);
            _entriesRoot.anchorMin = new Vector2(0f, 1f);
            _entriesRoot.anchorMax = new Vector2(1f, 1f);
            _entriesRoot.pivot = new Vector2(0.5f, 1f);
            _entriesRoot.anchoredPosition = new Vector2(0f, -26f);
            _entriesRoot.sizeDelta = new Vector2(-10f, Mathf.Max(60f, size.y - 32f));
            var rm = listGo.AddComponent<RectMask2D>();
            rm.padding = Vector4.zero;
            rm.softness = Vector2Int.zero;
            _entriesRoot.gameObject.SetActive(false);

            _emptyLabel = CompanionUi.CreateText(_root, "MissionEmptyLabel", "NO MISSION AVAILABLE AT THIS LOCATION.");
            var ert = (RectTransform)_emptyLabel.transform;
            ert.anchorMin = Vector2.zero;
            ert.anchorMax = Vector2.one;
            ert.pivot = new Vector2(0.5f, 0.5f);
            ert.offsetMin = new Vector2(16f, 16f);
            ert.offsetMax = new Vector2(-16f, -34f);
            _emptyLabel.alignment = TextAlignmentOptions.TopLeft;
            _emptyLabel.textWrappingMode = TextWrappingModes.Normal;
            _emptyLabel.fontSize = Mathf.Min(_emptyLabel.fontSize, 15f);
            _emptyLabel.text = "NO MISSION AVAILABLE AT THIS LOCATION.";
            _emptyLabel.gameObject.SetActive(false);
            return _root;
        }

        public void Activate(CompanionContext ctx)
        {
            _injected = false; _injectedState = null; _signature = string.Empty;
            _missionPage = 0; _visibleCount = 0;
            ClearEntries();
        }

        static string CurrentLocationName(string spaceObjectId)
        {
            try
            {
                string s = MGSC.Localization.Get("spaceobject." + spaceObjectId + ".name", false);
                if (!string.IsNullOrEmpty(s) && s != "spaceobject." + spaceObjectId + ".name") return s;
            }
            catch { }
            return spaceObjectId ?? string.Empty;
        }

        static void InjectScreen(PrepareRaidScreen screen, CompanionContext ctx)
        {
            if (screen == null || ctx == null || ctx.State == null) return;
            ctx.State.Resolve(screen);
            if (CompanionUi.FieldValue(screen, "_stations") == null) CompanionUi.SetField(screen, "_stations", ctx.Get<Stations>());
            if (CompanionUi.FieldValue(screen, "_factions") == null) CompanionUi.SetField(screen, "_factions", ctx.Get<Factions>());
            if (CompanionUi.FieldValue(screen, "_missions") == null) CompanionUi.SetField(screen, "_missions", ctx.Get<Missions>());
            if (CompanionUi.FieldValue(screen, "_mercenaries") == null) CompanionUi.SetField(screen, "_mercenaries", ctx.Get<Mercenaries>());
            if (CompanionUi.FieldValue(screen, "_travelMetadata") == null) CompanionUi.SetField(screen, "_travelMetadata", ctx.Get<TravelMetadata>());
            if (CompanionUi.FieldValue(screen, "_saveManager") == null) CompanionUi.SetField(screen, "_saveManager", ctx.Get<SaveManager>());
        }

        static Mission CloneMissionForStation(Mission s, string stationId)
        {
            return new Mission
            {
                IsStoryMission = s.IsStoryMission,
                CreationTime = s.CreationTime,
                ExpireTime = s.ExpireTime,
                StationId = stationId,
                StoryId = s.StoryId,
                StagesNameId = s.StagesNameId,
                BeneficiaryFactionId = s.BeneficiaryFactionId,
                VictimFactionId = s.VictimFactionId,
                BramfaturaId = s.BramfaturaId,
                ProcMissionType = s.ProcMissionType,
                ProcSubTypeVariant = s.ProcSubTypeVariant,
                ProcMissionNameIndex = s.ProcMissionNameIndex,
                BeneficiaryReputationDelta = s.BeneficiaryReputationDelta,
                VictimReputationDelta = s.VictimReputationDelta,
                OriginalRewardPoints = s.OriginalRewardPoints,
                RemainsRewardPoints = s.RemainsRewardPoints,
                RewardItems = s.RewardItems,
                RewardItemsExample = s.RewardItemsExample,
                MissionDifficulty = s.MissionDifficulty,
                MinTechLevel = s.MinTechLevel,
                WinCondition = s.WinCondition,
                WorldStructure = s.WorldStructure,
                LocationPlans = s.LocationPlans,
                IsBlocked = false,
                IsTransitionOverriden = s.IsTransitionOverriden,
                OverridenTransitionType = s.OverridenTransitionType
            };
        }

        List<Mission> CollectMissions(CompanionContext ctx, out List<Station> stationsAtLocation)
        {
            var result = new List<Mission>();
            stationsAtLocation = new List<Station>();
            var travel = ctx.Get<TravelMetadata>();
            var stations = ctx.Get<Stations>();
            var missions = ctx.Get<Missions>();
            string spaceObjectId = travel != null ? travel.CurrentSpaceObject : string.Empty;
            if (stations == null || stations.Values == null) return result;
            var seen = new HashSet<string>();
            foreach (var st in stations.Values)
            {
                if (st == null || st.SpaceObjectId != spaceObjectId) continue;
                stationsAtLocation.Add(st);
                if (missions == null || missions.Values == null) continue;
                foreach (var m in missions.Values)
                {
                    if (m == null || m.StationId != st.Id || m.IsBlocked) continue;
                    string key = m.StationId + "|" + m.StoryId + "|" + m.ProcMissionType + "|" + m.BeneficiaryFactionId + "|" + m.VictimFactionId;
                    if (seen.Add(key)) result.Add(m);
                }
            }
#if THOR_DEBUG
            // dev-only visual fixture: show several real missions at the current location for the website shot
            if (result.Count == 0 && stationsAtLocation.Count > 0 && missions != null && missions.Values != null)
            {
                try
                {
                    if (File.Exists(Path.Combine(Application.persistentDataPath, "force_mission.txt")))
                    {
                        var picked = new List<Mission>();
                        var storySeen = new HashSet<string>();
                        foreach (var m in missions.Values)
                        {
                            if (m == null || !storySeen.Add(m.StoryId)) continue;
                            picked.Add(m);
                            if (picked.Count >= 3) break;
                        }
                        for (int i = 0; i < picked.Count; i++)
                        {
                            var st = stationsAtLocation[i % stationsAtLocation.Count];
                            result.Add(CloneMissionForStation(picked[i], st.Id));
                        }
                    }
                }
                catch { }
            }
#endif
            return result;
        }

        static string GetMissionName(Mission mission, CompanionContext ctx)
        {
            try
            {
                if (mission.IsStoryMission)
                {
                    string key = "story." + mission.StoryId + ".name";
                    string v = MGSC.Localization.Get(key, false);
                    if (!string.IsNullOrEmpty(v) && v != key) return v;
                    return mission.StoryId;
                }
                var factions = ctx != null ? ctx.Get<Factions>() : null;
                if (factions != null)
                {
                    string n = MissionSystem.GetMissionName(factions, mission);
                    if (!string.IsNullOrEmpty(n)) return n;
                }
            }
            catch { }
            return mission.StoryId;
        }

        static string GetFactionName(string factionId)
        {
            if (string.IsNullOrEmpty(factionId)) return "?";
            try
            {
                string key = "faction." + factionId + ".name";
                string v = MGSC.Localization.Get(key, false);
                if (!string.IsNullOrEmpty(v) && v != key) return v;
            }
            catch { }
            return factionId;
        }

        static void BuildCompactText(Mission mission, CompanionContext ctx, string baseObjectives, out string text,
            out string typeName, out int tech, out int floors)
        {
            string techLabel = "TECH LEVEL";
            try
            {
                string loc = MGSC.Localization.Get("tooltip.TechLevel", false);
                if (!string.IsNullOrEmpty(loc) && loc != "tooltip.TechLevel") techLabel = loc.ToUpperInvariant();
            }
            catch { }
            tech = -1;
            var factions = ctx.Get<Factions>();
            if (factions != null)
            {
                try
                {
                    string locId = mission.WorldStructure != null ? mission.WorldStructure.StartLocationId : string.Empty;
                    string factionId; int baseTech;
                    MissionSystem.GetFactionEquipmentId(factions, locId, mission, out factionId, out baseTech);
                    tech = baseTech;
                }
                catch { }
            }
            string techLine = tech >= 0
                ? "<color=#FFFEC1>" + techLabel + "</color> " + tech
                : "<color=#FFFEC1>" + techLabel + "</color> —";
            string minLine = "  (minimum " + mission.MinTechLevel + ")";
            string floorsLabel = "FLOORS";
            try
            {
                string fl = MGSC.Localization.Get("tooltip.FloorsCount", false);
                if (!string.IsNullOrEmpty(fl) && fl != "tooltip.FloorsCount") floorsLabel = fl.ToUpperInvariant();
            }
            catch { }
            floors = 0;
            try { floors = MissionSystem.GetFloorsCount(mission); } catch { }
            string floorsLine = floors > 0 ? "\n<color=#FFFEC1>" + floorsLabel + "</color> " + floors : "";
            typeName = "";
            try
            {
                string key = "missiontype." + mission.ProcMissionType + ".name";
                string tv = MGSC.Localization.Get(key, false);
                typeName = (!string.IsNullOrEmpty(tv) && tv != key) ? tv : mission.ProcMissionType.ToString();
            }
            catch { typeName = mission.ProcMissionType.ToString(); }
            string missionName = GetMissionName(mission, ctx);
            text = "<color=#FFFEC1>MISSION</color> " + missionName + "\n" + baseObjectives
                + "\n\n<color=#FFFEC1>MISSION TYPE</color> " + typeName
                + "\n" + techLine + minLine + floorsLine;
        }

        MissionEntry CreateEntry(Mission mission, Station station, CompanionContext ctx)
        {
            var src = CompanionUi.ClonePrefab("UI/Space/PrepareRaidScreen");
            if (src == null) throw new Exception("Could not clone UI/Space/PrepareRaidScreen for a mission entry.");
            src.name = "MissionEntrySource";
            var comp = src.GetComponent<PrepareRaidScreen>();
            if (comp == null) { UnityEngine.Object.Destroy(src); throw new Exception("PrepareRaidScreen component missing on mission entry clone."); }
            comp.enabled = false;
            InjectScreen(comp, ctx);
            comp.Configure(mission, false);
            var info = CompanionUi.FindDeep(src.transform, "InfoBlock") as RectTransform;
            if (info == null) { UnityEngine.Object.Destroy(src); throw new Exception("PrepareRaidScreen InfoBlock missing in mission entry."); }
            CompanionUi.HideDeep(info, "MercenaryBlock");
            CompanionUi.HideDeep(info, "PeaceVisitBlock");
            CompanionUi.HideDeep(info, "SwapSideToDefenseButton");
            CompanionUi.HideDeep(info, "SwapSideToAttackButton");
            info.SetParent(_entriesRoot, false);
            info.anchorMin = info.anchorMax = info.pivot = new Vector2(0f, 1f);
            info.anchoredPosition = Vector2.zero;
            float w = Mathf.Max(120f, (_entriesRoot != null ? (_entriesRoot.rect.width > 10f ? _entriesRoot.rect.width : _panelW - 16f) : _panelW - 16f));
            info.sizeDelta = new Vector2(w, info.sizeDelta.y);
            // Banner: repurpose ProcMissionName as the Faction A vs Faction B label; hide the other
            // duplicated game title/type texts (mission name/type are in the compact body).
            CompanionUi.HideDeep(info, "ProcMissionType");
            CompanionUi.HideDeep(info, "StoryMissionName");
            var mb = CompanionUi.FindDeep(info, "MissionBlock") as RectTransform;
            if (mb != null)
            {
                mb.anchorMin = mb.anchorMax = new Vector2(0.5f, 1f);
                mb.pivot = new Vector2(0.5f, 1f);
                mb.anchoredPosition = Vector2.zero;
                mb.sizeDelta = new Vector2(w, mb.sizeDelta.y);
            }
            var procNameTf = CompanionUi.FindDeep(info, "ProcMissionName") as RectTransform;
            var procName = procNameTf != null ? procNameTf.GetComponent<TextMeshProUGUI>() : null;
            if (procName != null)
            {
                string f1 = GetFactionName(mission.BeneficiaryFactionId);
                string f2 = GetFactionName(mission.VictimFactionId);
                procName.gameObject.SetActive(true);
                procNameTf.anchorMin = Vector2.zero;
                procNameTf.anchorMax = Vector2.one;
                procNameTf.pivot = new Vector2(0.5f, 0.5f);
                procNameTf.offsetMin = new Vector2(114f, 0f);
                procNameTf.offsetMax = new Vector2(-4f, 0f);
                procName.alignment = TextAlignmentOptions.Left;
                procName.fontSize = Mathf.Min(procName.fontSize, 13f);
                procName.textWrappingMode = TextWrappingModes.NoWrap;
                procName.overflowMode = TextOverflowModes.Ellipsis;
                procName.raycastTarget = false;
                procName.text = f1 + " <color=#FFFEC1>VS</color> " + f2;
            }
            var layout = info.GetComponent<LayoutElement>();
            var obj = CompanionUi.Field<TextMeshProUGUI>(comp, "_objectivesText");
            if (obj == null)
            {
                var d = CompanionUi.FindDeep(info, "Desc");
                if (d != null) obj = d.GetComponent<TextMeshProUGUI>();
            }
            if (obj == null)
            {
                UnityEngine.Object.Destroy(info.gameObject);
                UnityEngine.Object.Destroy(src);
                throw new Exception("PrepareRaidScreen _objectivesText missing in mission entry.");
            }
            string baseObj = obj.text ?? string.Empty;
            string compact, typeName; int tech, floors;
            BuildCompactText(mission, ctx, baseObj, out compact, out typeName, out tech, out floors);
            obj.text = compact;
            try { obj.ForceMeshUpdate(); } catch { }
            var refreshDesc = typeof(PrepareRaidScreen).GetMethod("RefreshDescBlockHeight", BindingFlags.Instance | BindingFlags.NonPublic);
            if (refreshDesc != null)
            {
                try { refreshDesc.Invoke(comp, null); } catch { }
            }
            float h = layout != null && layout.preferredHeight > 1f ? layout.preferredHeight : info.sizeDelta.y;
            if (h < 50f) h = 80f;
            info.sizeDelta = new Vector2(w, h);
            info.localScale = Vector3.one;
            var e = new MissionEntry
            {
                Mission = mission, Station = station, Source = src, Info = info, Screen = comp,
                Objectives = obj, Layout = layout, BaseObjectives = baseObj, Height = h
            };
            return e;
        }

        void ClearEntries()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e.Info != null) UnityEngine.Object.Destroy(e.Info.gameObject);
                if (e.Source != null) UnityEngine.Object.Destroy(e.Source);
            }
            _entries.Clear();
            _signature = string.Empty;
            _missionPage = 0; _visibleCount = 0;
        }

        void ShowEmpty(string title, string reason)
        {
            if (_entriesRoot != null && _entriesRoot.gameObject.activeSelf) _entriesRoot.gameObject.SetActive(false);
            if (_emptyLabel != null)
            {
                _emptyLabel.text = reason ?? "NO MISSION AVAILABLE AT THIS LOCATION.";
                if (!_emptyLabel.gameObject.activeSelf) _emptyLabel.gameObject.SetActive(true);
            }
            if (_caption1 != null)
            {
                _caption1.gameObject.SetActive(true);
                _caption1.text = title ?? "MISSION";
            }
            if (_caption2 != null)
            {
                _caption2.text = "";
                _caption2.gameObject.SetActive(false);
            }
        }

        public void Update(CompanionContext ctx)
        {
            var st = ctx.State;
            if (st == null)
            {
                ClearEntries();
                ShowEmpty("MISSION", "NO MISSION AVAILABLE AT THIS LOCATION.");
                return;
            }
            var travel = ctx.Get<TravelMetadata>();
            var stations = ctx.Get<Stations>();
            var missions = ctx.Get<Missions>();
            var factions = ctx.Get<Factions>();
            var mercenaries = ctx.Get<Mercenaries>();
            var saveManager = ctx.Get<SaveManager>();
            bool haveStateObjects = stations != null || missions != null || factions != null || travel != null || mercenaries != null;
            bool injectMissing = CompanionUi.FieldValue(_screen, "_stations") == null
                || CompanionUi.FieldValue(_screen, "_factions") == null
                || CompanionUi.FieldValue(_screen, "_missions") == null
                || CompanionUi.FieldValue(_screen, "_mercenaries") == null
                || CompanionUi.FieldValue(_screen, "_travelMetadata") == null;
            if (haveStateObjects && (!_injected || _injectedState != st || injectMissing))
            {
                _injectedState = st;
                InjectScreen(_screen, ctx);
                _injected = true;
            }
            string spaceObjectId = travel != null ? travel.CurrentSpaceObject : string.Empty;
            string locName = CurrentLocationName(spaceObjectId);
            List<Station> stationsHere;
            var list = CollectMissions(ctx, out stationsHere);
#if THOR_DEBUG
            string midbg = "space.mission travel=" + (travel != null) + " spaceObject=" + spaceObjectId
                + " stations=" + (stations != null && stations.Values != null ? stations.Values.Count : 0)
                + " missions=" + (list != null ? list.Count : 0) + " here=" + (stationsHere != null ? stationsHere.Count : 0)
                + " picked=" + (list != null && list.Count > 0 ? list[0].StationId + "/" + list[0].StoryId : "none");
            if (midbg != _dbgLast) { _dbgLast = midbg; CompanionDiagnostics.Log(midbg); }
#endif
            if (list == null || list.Count == 0)
            {
                ClearEntries();
                ShowEmpty(string.IsNullOrEmpty(locName) ? "MISSION" : locName.ToUpperInvariant(),
                    "NO MISSION AVAILABLE AT THIS LOCATION.");
                return;
            }
            if (_emptyLabel != null && _emptyLabel.gameObject.activeSelf) _emptyLabel.gameObject.SetActive(false);
            if (_entriesRoot != null && !_entriesRoot.gameObject.activeSelf) _entriesRoot.gameObject.SetActive(true);
            if (_caption1 != null)
            {
                _caption1.gameObject.SetActive(true);
                _caption1.text = string.IsNullOrEmpty(locName) ? "MISSION" : locName.ToUpperInvariant();
            }
            if (_caption2 != null)
            {
                _caption2.text = "";
                _caption2.gameObject.SetActive(false);
            }
            if (_detailsBlock != null && _detailsBlock.activeSelf) _detailsBlock.SetActive(false);
            CompanionUi.HideDeep(_root, "MercenaryBlock");
            CompanionUi.HideDeep(_root, "StartMissionButton");
            CompanionUi.HideDeep(_root, "CommonScrollBar");
            CompanionUi.HideDeep(_root, "SwapSideToDefenseButton");
            CompanionUi.HideDeep(_root, "SwapSideToAttackButton");
            CompanionUi.HideDeep(_root, "PeaceVisitBlock");

            string sig = string.Empty;
            for (int i = 0; i < list.Count; i++)
            {
                var m = list[i];
                sig += m.StationId + "|" + m.StoryId + "|" + m.ProcMissionType + "|" + m.BeneficiaryFactionId + "|" + m.VictimFactionId + "|" + m.MinTechLevel + ";";
            }
            if (sig != _signature)
            {
                ClearEntries();
                _signature = sig;
                for (int i = 0; i < list.Count; i++)
                {
                    var m = list[i];
                    Station stn = null;
                    if (stationsHere != null && stationsHere.Count > 0) stn = stationsHere[i % stationsHere.Count];
                    if (stn == null && stations != null) stn = stations.Get(m.StationId, false);
                    try
                    {
                        var e = CreateEntry(m, stn, ctx);
                        _entries.Add(e);
                    }
                    catch (Exception ee)
                    {
                        CompanionDiagnostics.Report("build mission entry", ee,
                            "Mission '" + m.StoryId + "' at station '" + m.StationId + "' could not be built. Check the mission fields/station data or companion-errors.txt.",
                            screen: ctx.ScreenId, panel: "mission", element: "space.mission", title: "MISSION ENTRY ERROR");
                    }
                }
            }
            float rootW = _entriesRoot != null && _entriesRoot.rect.width > 10f ? _entriesRoot.rect.width : Mathf.Max(120f, _panelW - 16f);
            float avail = _entriesRoot != null && _entriesRoot.rect.height > 10f ? _entriesRoot.rect.height : Mathf.Max(80f, _panelH - 32f);
            int visible = 0;
            float fitY = 0f;
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e == null || e.Info == null) continue;
                if (visible > 0 && fitY + e.Height > avail) break;
                fitY += e.Height + 6f;
                visible++;
            }
            if (visible < 1) visible = 1;
            int pages = (_entries.Count + visible - 1) / visible;
            if (_missionPage >= pages) _missionPage = 0;
            _visibleCount = visible;
            int start = _missionPage * visible;
            int shown = 0;
            float y = 0f;
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e == null || e.Info == null) continue;
                bool show = i >= start && shown < visible;
                if (e.Info.gameObject.activeSelf != show) e.Info.gameObject.SetActive(show);
                if (!show) continue;
                e.Info.anchoredPosition = new Vector2(0f, -y);
                e.Info.sizeDelta = new Vector2(rootW, e.Height);
                y += e.Height + 6f;
                shown++;
            }
        }

        public string TapHint
        {
            get
            {
                if (_entries.Count <= _visibleCount || _visibleCount <= 0) return null;
                int pages = (_entries.Count + _visibleCount - 1) / _visibleCount;
                return "MISSION " + (_missionPage + 1) + "/" + pages + "  -  TAP FOR NEXT";
            }
        }

        public bool HandleTap()
        {
            if (_entries.Count <= _visibleCount || _visibleCount <= 0) return false;
            int pages = (_entries.Count + _visibleCount - 1) / _visibleCount;
            if (_missionPage + 1 < pages)
            {
                _missionPage++;
#if THOR_DEBUG
                CompanionDiagnostics.Log("tap: mission page " + (_missionPage + 1) + "/" + pages);
#endif
                return true;
            }
            _missionPage = 0;
            return false;
        }

        public void Deactivate()
        {
            _injected = false; _injectedState = null; _signature = string.Empty;
            _missionPage = 0; _visibleCount = 0;
            ClearEntries();
        }

        public void Dispose()
        {
            ClearEntries();
            if (_root != null) UnityEngine.Object.Destroy(_root.gameObject);
            if (_source != null) UnityEngine.Object.Destroy(_source);
            _root = null; _source = null;
        }
    }
}

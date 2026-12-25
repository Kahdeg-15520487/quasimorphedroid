using System;
using System.Collections.Generic;
using MGSC;
using Newtonsoft.Json;
using UnityEngine;

namespace Quasimorph.Companion
{
    /// <summary>Bridge between the portable companion engine and a platform host.</summary>
    public interface ICompanionTransport
    {
        void Log(string message);
        // Returns false if the frame could not be handed to the display transport.
        bool SendFrame(byte[] rgba, int width, int height);
    }

    public sealed class CompanionContext
    {
        public MGSC.State State;
        public bool IsRaid;
        public float Time;
        // Page/screen id currently being built or updated, so element diagnostics name the page.
        public string ScreenId = string.Empty;

        public T Get<T>() where T : class
        {
            try { return State == null ? null : State.Get(typeof(T)) as T; }
            catch { return null; }
        }
    }

    /// <summary>Optional element interaction for companion-screen taps (view-only otherwise).</summary>
    public interface ICompanionTapTarget
    {
        // Returns true if the tap was consumed (e.g. next mission page); false lets the host cycle screens.
        bool HandleTap();
    }

    public interface ICompanionTapHint
    {
        // Optional context-specific hint shown at the bottom instead of the generic page hint.
        string TapHint { get; }
    }

    /// <summary>A visual widget built from game UGUI prefabs and driven read-only.</summary>
    public interface ICompanionElement
    {
        RectTransform Build(Transform parent, Vector2 size);
        void Activate(CompanionContext ctx);
        void Update(CompanionContext ctx);
        void Deactivate();
        void Dispose();
    }

    public interface ICompanionElementFactory
    {
        ICompanionElement Create();
    }

    // ------------------------------------------------------------------ layout document

    public sealed class LayoutDocument
    {
        [JsonProperty("version")] public int Version = 1;
        [JsonProperty("canvas")] public CanvasSpec Canvas = new CanvasSpec();
        [JsonProperty("screens")] public Dictionary<string, ScreenLayout> Screens = new Dictionary<string, ScreenLayout>();
        [JsonProperty("modes")] public Dictionary<string, List<string>> Modes = new Dictionary<string, List<string>>();
        [JsonProperty("panels")] public Dictionary<string, PanelLayout> Panels = new Dictionary<string, PanelLayout>();
    }

    public sealed class CanvasSpec
    {
        [JsonProperty("width")] public float Width = 640f;
        [JsonProperty("height")] public float Height = 557f;
    }

    public sealed class ScreenLayout
    {
        [JsonProperty("grid")] public GridSpec Grid = new GridSpec();
        [JsonProperty("panels")] public List<PlacementSpec> Panels = new List<PlacementSpec>();
    }

    public sealed class GridSpec
    {
        [JsonProperty("cols")] public int Cols = 1;
        [JsonProperty("rows")] public int Rows = 1;
        [JsonProperty("margin")] public float Margin = 0f;
        [JsonProperty("gap")] public float Gap = 0f;
    }

    public sealed class PlacementSpec
    {
        [JsonProperty("slot")] public string Slot = string.Empty;
        [JsonProperty("panel")] public string Panel = string.Empty;
        [JsonProperty("cell")] public int[] Cell = new int[4];
    }

    public sealed class PanelLayout
    {
        [JsonProperty("elements")] public List<ElementSpec> Elements = new List<ElementSpec>();
    }

    public sealed class ElementSpec
    {
        [JsonProperty("id")] public string Id = string.Empty;
        [JsonProperty("rect")] public float[] Rect = new[] { 0f, 0f, 1f, 1f };
        [JsonProperty("fit")] public string Fit = "stretch";
    }

    public sealed class LayoutIssue
    {
        public string Phase = "validate";
        public string Screen = string.Empty;
        public string Slot = string.Empty;
        public string Panel = string.Empty;
        public string Element = string.Empty;
        public string JsonPath = string.Empty;
        public string Actual = string.Empty;
        public string Expected = string.Empty;
        public string Hint = string.Empty;
        public Exception Exception;

        public override string ToString()
        {
            return Phase + " " + JsonPath + " actual=" + Actual + " expected=" + Expected;
        }
    }
}

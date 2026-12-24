using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace Quasimorph.Companion
{
    public sealed class DiagnosticRecord
    {
        public string Id = "E00";
        public string Time = string.Empty;
        public string Phase = string.Empty;
        public string Screen = string.Empty;
        public string Slot = string.Empty;
        public string Panel = string.Empty;
        public string Element = string.Empty;
        public string JsonPath = string.Empty;
        public string Actual = string.Empty;
        public string Expected = string.Empty;
        public string ExceptionType = string.Empty;
        public string ExceptionMessage = string.Empty;
        public string Stack = string.Empty;
        public string Hint = string.Empty;
        public string Title = string.Empty;
        public int Count = 1;
        public string Key = string.Empty;
    }

    /// <summary>Error ring + plain actionable user-facing diagnostic text for layout testers/mod authors.</summary>
    public static class CompanionDiagnostics
    {
        public const int MaxRecords = 64;
        const string ExportFileName = "companion-errors.txt";
        static readonly List<DiagnosticRecord> _records = new List<DiagnosticRecord>();
        static ICompanionTransport _transport;
        static int _nextId = 1;

        public static int Count { get { return _records.Count; } }
        public static IReadOnlyList<DiagnosticRecord> Records { get { return _records; } }

        public static void AttachTransport(ICompanionTransport transport)
        {
            _transport = transport;
        }

        public static void Log(string message)
        {
            try { if (_transport != null) _transport.Log("[Companion] " + message); }
            catch { }
        }

        public static DiagnosticRecord Report(string phase, Exception ex = null, string hint = null,
            string screen = null, string slot = null, string panel = null, string element = null,
            string jsonPath = null, string actual = null, string expected = null, string title = null)
        {
            try
            {
                string exType = ex == null ? string.Empty : ex.GetType().Name;
                string exMsg = ex == null ? string.Empty : (ex.Message ?? string.Empty);
                string key = (phase ?? "") + "|" + (screen ?? "") + "|" + (slot ?? "") + "|" + (panel ?? "") + "|" +
                             (element ?? "") + "|" + (jsonPath ?? "") + "|" + (actual ?? "") + "|" + exType + "|" + exMsg;
                DiagnosticRecord existing = null;
                for (int i = 0; i < _records.Count; i++)
                {
                    if (_records[i].Key == key) { existing = _records[i]; break; }
                }
                if (existing != null)
                {
                    existing.Count++;
                    existing.Time = DateTime.Now.ToString("HH:mm:ss");
                    Log(existing.Id + " repeated x" + existing.Count + ": " + (existing.Title ?? existing.Phase) +
                        " " + (existing.Panel ?? "") + "/" + (existing.Element ?? ""));
                    return existing;
                }
                var rec = new DiagnosticRecord
                {
                    Id = "E" + (_nextId++).ToString("00"),
                    Time = DateTime.Now.ToString("HH:mm:ss"),
                    Phase = phase ?? string.Empty,
                    Screen = screen ?? string.Empty,
                    Slot = slot ?? string.Empty,
                    Panel = panel ?? string.Empty,
                    Element = element ?? string.Empty,
                    JsonPath = jsonPath ?? string.Empty,
                    Actual = actual ?? string.Empty,
                    Expected = expected ?? string.Empty,
                    ExceptionType = exType,
                    ExceptionMessage = exMsg,
                    Stack = ex == null ? string.Empty : (ex.ToString() ?? string.Empty),
                    Hint = hint ?? string.Empty,
                    Title = title ?? string.Empty,
                    Key = key,
                    Count = 1
                };
                _records.Insert(0, rec);
                while (_records.Count > MaxRecords) _records.RemoveAt(_records.Count - 1);
                Log(rec.Id + " " + FormatPlain(rec));
                TryWriteExport();
                return rec;
            }
            catch (Exception e)
            {
                // Last-resort: diagnostics must not throw into the game.
                try { if (_transport != null) _transport.Log("[Companion] diagnostics failure: " + e.GetType().Name + ": " + e.Message); } catch { }
                return new DiagnosticRecord { Id = "E??", Phase = phase ?? "error", Title = title ?? "ERROR" };
            }
        }

        public static DiagnosticRecord ReportIssue(LayoutIssue issue)
        {
            if (issue == null) return Report("validate", null, "Unknown layout error.", title: "LAYOUT ERROR");
            return Report(issue.Phase, issue.Exception,
                string.IsNullOrEmpty(issue.Hint) ? null : issue.Hint,
                issue.Screen, issue.Slot, issue.Panel, issue.Element, issue.JsonPath, issue.Actual, issue.Expected,
                issue.Phase == "validate" ? "LAYOUT ERROR" : "LAYOUT PARSE ERROR");
        }

        public static void Clear()
        {
            _records.Clear();
            _nextId = 1;
            try { File.Delete(Path.Combine(Application.persistentDataPath, ExportFileName)); } catch { }
        }

        public static string FormatPlain(DiagnosticRecord r)
        {
            if (r == null) return "COMPANION ERROR";
            var sb = new StringBuilder();
            string title = string.IsNullOrEmpty(r.Title) ? ("COMPANION ERROR (" + r.Phase + ")") : r.Title;
            sb.Append(title).Append(" [").Append(r.Id).Append("]");
            if (!string.IsNullOrEmpty(r.Screen)) sb.Append("\nScreen: ").Append(r.Screen);
            if (!string.IsNullOrEmpty(r.Slot)) sb.Append("\nSlot: ").Append(r.Slot);
            if (!string.IsNullOrEmpty(r.Panel)) sb.Append("\nPanel: ").Append(r.Panel);
            if (!string.IsNullOrEmpty(r.Element)) sb.Append("\nElement: ").Append(r.Element);
            sb.Append("\nPhase: ").Append(string.IsNullOrEmpty(r.Phase) ? "unknown" : r.Phase);
            if (!string.IsNullOrEmpty(r.JsonPath)) sb.Append("\nPath: ").Append(r.JsonPath);
            if (!string.IsNullOrEmpty(r.Actual)) sb.Append("\nActual: ").Append(r.Actual);
            if (!string.IsNullOrEmpty(r.Expected)) sb.Append("\nExpected: ").Append(r.Expected);
            if (!string.IsNullOrEmpty(r.ExceptionType))
            {
                sb.Append("\n").Append(r.ExceptionType);
                if (!string.IsNullOrEmpty(r.ExceptionMessage)) sb.Append(": ").Append(r.ExceptionMessage);
            }
            if (!string.IsNullOrEmpty(r.Hint)) sb.Append("\nHint: ").Append(r.Hint);
            if (r.Count > 1) sb.Append("\nSeen: x").Append(r.Count);
            return sb.ToString();
        }

        public static string BuildReportText()
        {
            var sb = new StringBuilder();
            sb.Append("Quasimorph companion diagnostics\n");
            sb.Append("Records: ").Append(_records.Count).Append("\n\n");
            for (int i = 0; i < _records.Count; i++)
            {
                var r = _records[i];
                sb.Append("----- ").Append(r.Id).Append(" ").Append(r.Time).Append(" -----\n");
                sb.Append(FormatPlain(r)).Append('\n');
                if (!string.IsNullOrEmpty(r.Stack)) sb.Append("Stack:\n").Append(r.Stack).Append('\n');
                sb.Append('\n');
            }
            return sb.ToString();
        }

        public static string LastSummary()
        {
            try
            {
                if (_records.Count == 0) return "";
                var r = _records[0];
                string where = "";
                if (!string.IsNullOrEmpty(r.Panel)) where += " panel=" + r.Panel;
                if (!string.IsNullOrEmpty(r.Element)) where += " element=" + r.Element;
                return r.Id + " " + (string.IsNullOrEmpty(r.Title) ? r.Phase : r.Title) + where
                    + (r.Count > 1 ? " x" + r.Count : "");
            }
            catch { return ""; }
        }

        public static string GetExportHint()
        {
            return "See Options > Companion diagnostics or companion-errors.txt.";
        }

        public static void TryWriteExport()
        {
            try
            {
                string dir = Application.persistentDataPath;
                if (string.IsNullOrEmpty(dir)) return;
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, ExportFileName), BuildReportText());
            }
            catch { }
        }
    }
}

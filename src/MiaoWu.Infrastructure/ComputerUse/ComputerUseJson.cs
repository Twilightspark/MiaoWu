using System;
using System.Collections.Generic;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.ComputerUse
{
    /// <summary>helper 的 JSON 响应 → Core 模型。字段缺失时用安全默认值，不抛异常。</summary>
    internal static class ComputerUseJson
    {
        public static ComputerObservation ParseObservation(JsonValue result)
        {
            var observation = new ComputerObservation();
            if (result == null)
            {
                return observation;
            }

            observation.Desktop = ParseDesktop(result.Get("desktop"));
            observation.ActiveWindowId = Text(result, "activeWindow");
            JsonValue windows = result.Get("windows");
            if (windows != null && windows.Kind == JsonKind.Array)
            {
                foreach (JsonValue item in windows.Items)
                {
                    ComputerWindowInfo window = ParseWindow(item);
                    if (window != null)
                    {
                        observation.Windows.Add(window);
                    }
                }
            }

            observation.Snapshot = ParseSnapshot(result.Get("snapshot"));
            ReadWarnings(result.Get("warnings"), observation.Warnings);
            return observation;
        }

        public static ComputerActionResult ParseAction(JsonValue result)
        {
            var action = new ComputerActionResult();
            if (result == null)
            {
                return action;
            }

            action.Dispatched = Bool(result, "dispatched", false);
            action.Mode = Text(result, "mode") ?? string.Empty;
            action.ForegroundChanged = Bool(result, "foregroundChanged", false);
            action.TitleChanged = Bool(result, "titleChanged", false);
            action.ActiveWindowId = Text(result, "activeWindow");
            action.SnapshotId = Text(result, "snapshotId");
            action.CursorX = NullableInt(result, "cursorX");
            action.CursorY = NullableInt(result, "cursorY");
            ReadWarnings(result.Get("warnings"), action.Warnings);
            return action;
        }

        public static ComputerAppResult ParseApp(JsonValue result)
        {
            var app = new ComputerAppResult();
            if (result == null)
            {
                return app;
            }

            app.WindowId = Text(result, "windowId");
            app.ProcessId = Int(result, "processId", 0);
            app.ProcessName = Text(result, "app") ?? string.Empty;
            app.Message = Text(result, "message") ?? string.Empty;
            ReadWarnings(result.Get("warnings"), app.Warnings);
            return app;
        }

        private static ComputerDesktopState ParseDesktop(JsonValue node)
        {
            if (node == null || node.Kind != JsonKind.Object)
            {
                return ComputerDesktopState.Normal();
            }

            return new ComputerDesktopState
            {
                Locked = Bool(node, "locked", false),
                Secure = Bool(node, "secure", false),
                SessionId = Int(node, "session", 1),
                DesktopName = Text(node, "name") ?? "Default"
            };
        }

        private static ComputerSnapshot ParseSnapshot(JsonValue node)
        {
            if (node == null || node.Kind != JsonKind.Object)
            {
                return null;
            }

            var snapshot = new ComputerSnapshot
            {
                Id = Text(node, "id") ?? string.Empty,
                WindowId = Text(node, "windowId") ?? string.Empty,
                WindowTitle = Text(node, "title") ?? string.Empty,
                WindowBounds = ParseRect(node.Get("bounds")),
                ClientBounds = ParseRect(node.Get("client")),
                Tree = Text(node, "tree") ?? string.Empty,
                ElementCount = Int(node, "elements", 0),
                Capability = Text(node, "capability") ?? string.Empty,
                Truncated = Bool(node, "truncated", false)
            };

            JsonValue image = node.Get("image");
            if (image != null && image.Kind == JsonKind.Object)
            {
                snapshot.Image = new ComputerImageInfo
                {
                    Path = Text(image, "path") ?? string.Empty,
                    MimeType = Text(image, "mime") ?? "image/jpeg",
                    Width = Int(image, "width", 0),
                    Height = Int(image, "height", 0),
                    Sha256 = Text(image, "sha256")
                };
            }

            ReadWarnings(node.Get("warnings"), snapshot.Warnings);
            return snapshot;
        }

        private static ComputerWindowInfo ParseWindow(JsonValue node)
        {
            if (node == null || node.Kind != JsonKind.Object)
            {
                return null;
            }

            return new ComputerWindowInfo
            {
                Id = Text(node, "id") ?? string.Empty,
                ProcessName = Text(node, "app") ?? string.Empty,
                ProcessId = Int(node, "processId", 0),
                Title = Text(node, "title") ?? string.Empty,
                ClassName = Text(node, "class") ?? string.Empty,
                Bounds = ParseRect(node.Get("bounds")),
                ClientBounds = ParseRect(node.Get("client")),
                IsVisible = Bool(node, "visible", true),
                IsMinimized = Bool(node, "minimized", false),
                IsForeground = Bool(node, "foreground", false),
                IsElevated = Bool(node, "elevated", false),
                IsBlocked = Bool(node, "blocked", false),
                Capability = Text(node, "capability") ?? string.Empty
            };
        }

        private static ComputerRect ParseRect(JsonValue node)
        {
            if (node == null || node.Kind != JsonKind.Array || node.Items.Count < 4)
            {
                return new ComputerRect();
            }

            return new ComputerRect
            {
                Left = node.Items[0].AsInt(0),
                Top = node.Items[1].AsInt(0),
                Width = node.Items[2].AsInt(0),
                Height = node.Items[3].AsInt(0)
            };
        }

        private static void ReadWarnings(JsonValue node, IList<string> target)
        {
            if (node == null || node.Kind != JsonKind.Array)
            {
                return;
            }

            foreach (JsonValue item in node.Items)
            {
                if (item != null && item.Kind == JsonKind.String && !string.IsNullOrWhiteSpace(item.AsString()))
                {
                    target.Add(item.AsString());
                }
            }
        }

        private static string Text(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? null : value.AsString(null);
        }

        private static int Int(JsonValue parent, string key, int fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsInt(fallback);
        }

        private static int? NullableInt(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null || value.Kind == JsonKind.Null ? (int?)null : value.AsInt(0);
        }

        private static bool Bool(JsonValue parent, string key, bool fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsBoolean(fallback);
        }
    }
}

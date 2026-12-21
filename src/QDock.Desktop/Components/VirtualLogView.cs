using System;
using System.Collections.Generic;
using AwAUI.Controls;
using AwAUI.UI;

namespace QDock.Desktop.Components;

/// <summary>
/// 虚拟化日志流视图（基于 AwAUI.Controls.ItemsRepeater），
/// 避免数千行日志直接渲染造成卡顿，同时避免在 .awaui 中引入 AwAUI.Controls 与 AwA.Arc 标签撞名。
/// </summary>
public sealed class VirtualLogView : Component
{
    private readonly Func<object?, Node> _itemTemplate;
    private readonly Func<object?, object> _itemKey;
    private readonly ScrollController _scroll = new();
    private int _lastCount;

    public VirtualLogView()
    {
        _scroll.ScrollbarWidth = ScrollbarWidth.Thin;
        _itemTemplate = item =>
        {
            var (idx, line) = item is LogEntry entry ? (entry.Index, entry.Text) : (0, string.Empty);
            var colorClass = ClassifyLine(line);
            return new Div
            {
                Class = "flex h-5 items-center gap-2 overflow-hidden px-2 font-mono text-xs",
                Children =
                [
                    new Text($"{idx + 1,4}") { Class = "w-10 shrink-0 text-right text-muted" },
                    new Text(string.IsNullOrEmpty(line) ? " " : line) { Class = $"min-w-0 flex-1 truncate {colorClass}" }
                ]
            };
        };
        _itemKey = item => item is LogEntry entry ? entry.Index : 0;
    }

    private sealed record LogEntry(int Index, string Text);

    public IReadOnlyList<string> Lines { get; set; } = [];
    public bool AutoScroll { get; set; } = true;
    public bool ShowLineNumbers { get; set; } = true;
    public string EmptyText { get; set; } = "暂无日志输出。";

    protected override Node Build()
    {
        if (Lines.Count == 0)
        {
            _lastCount = 0;
            return new Div
            {
                Class = "flex h-full w-full items-center justify-center p-4",
                Children = [new Text(EmptyText) { Class = "text-xs text-muted" }]
            };
        }

        if (AutoScroll && Lines.Count > _lastCount)
        {
            _scroll.ScrollTo(0, Lines.Count * 20f);
        }
        _lastCount = Lines.Count;

        var items = new LogEntry[Lines.Count];
        for (int i = 0; i < Lines.Count; i++)
        {
            items[i] = new LogEntry(i, Lines[i]);
        }

        return new ItemsRepeater
        {
            Class = "min-h-0 flex-1 h-full w-full overflow-x-hidden overflow-y-auto",
            ItemsSource = items,
            ItemHeight = 20,
            ItemTemplate = _itemTemplate,
            ItemKey = _itemKey,
            ScrollController = _scroll
        };
    }

    private static string ClassifyLine(string line)
    {
        if (line.StartsWith("[QDock] Error:", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("[stderr]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("error", StringComparison.OrdinalIgnoreCase)
            || line.Contains("panic", StringComparison.OrdinalIgnoreCase))
        {
            return "text-danger";
        }
        if (line.StartsWith("[QDock] Succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return "text-success";
        }
        if (line.StartsWith("[QDock]", StringComparison.Ordinal))
        {
            return "text-accent";
        }
        return "text-foreground";
    }
}

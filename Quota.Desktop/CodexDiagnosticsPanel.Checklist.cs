using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Quota.Core;

namespace Quota.Desktop;

internal sealed partial class CodexDiagnosticsPanel
{
    private sealed record CheckRow(AppIcon Mark, TextBlock Status, StackPanel Issues)
    {
        public CodexScanState State { get; set; }
    }

    private readonly Dictionary<CodexScanCheck, CheckRow> checklist = new();

    private Border BuildChecklist()
    {
        var list = new StackPanel();
        var heading = Copy(L.F("检查清单", "Scan results"), 17, bold: true);
        heading.Margin = new(3, 0, 3, 7);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        list.Children.Add(heading);

        Add(CodexScanCheck.Network, "globe", L.F("网络与代理", "Network & proxy"));
        Add(CodexScanCheck.System, "monitor", L.F("系统网络配置", "System network"));
        Add(CodexScanCheck.Runtime, "activity", L.F("Codex 程序", "Codex runtime"));
        Add(CodexScanCheck.Account, "user-round", L.F("账号与服务", "Account & service"));
        Add(CodexScanCheck.Workspaces, "folder-search", L.F("本地工作空间", "Local workspaces"));
        return SettingsControls.Card(list, 14);

        void Add(CodexScanCheck key, string icon, string label)
        {
            var line = new DockPanel { Margin = new(3, 6, 3, 6) };
            var glyph = IconTile(icon, "DataBlue", 33, 17);
            DockPanel.SetDock(glyph, Dock.Left);
            glyph.Margin = new(0, 0, 10, 0);
            line.Children.Add(glyph);
            var end = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var mark = new AppIcon { Width = 15, Height = 15, Margin = new(0, 0, 6, 0) };
            var status = Copy("", 13, true, bold: true); status.VerticalAlignment = VerticalAlignment.Center;
            end.Children.Add(mark); end.Children.Add(status);
            DockPanel.SetDock(end, Dock.Right); line.Children.Add(end);
            var title = Copy(label, 15, bold: true); title.VerticalAlignment = VerticalAlignment.Center; title.Margin = new(0, 0, 8, 0);
            line.Children.Add(title);
            var issues = new StackPanel { Margin = new(3, 0, 3, 5), Visibility = Visibility.Collapsed };
            checklist[key] = new(mark, status, issues);
            if (checklist.Count > 1)
            {
                var rule = new Border { Height = 1 };
                rule.SetResourceReference(Border.BackgroundProperty, "BorderBrush"); list.Children.Add(rule);
            }
            list.Children.Add(line); list.Children.Add(issues);
        }
    }

    private void ResetChecklist()
    {
        foreach (var (key, row) in checklist)
        {
            row.Issues.Children.Clear();
            row.Issues.Visibility = Visibility.Collapsed;
            SetCheck(key, CodexScanState.Waiting);
        }
    }

    private void SetCheck(CodexScanCheck key, CodexScanState state)
    {
        var row = checklist[key];
        row.State = state;
        var (kind, ink, caption) = state switch
        {
            CodexScanState.Checking => ("loader-circle", "DataBlue", L.F("检查中", "Checking")),
            CodexScanState.Passed => ("check", "DataTeal", L.F("通过", "Passed")),
            CodexScanState.Attention => ("x", "Error", L.F("发现问题", "Issues found")),
            CodexScanState.Skipped => ("minus", "Muted", L.F("未检查", "Skipped")),
            _ => ("clock", "Muted", L.F("待扫描", "Ready"))
        };
        row.Status.Text = caption;
        row.Status.SetResourceReference(TextBlock.ForegroundProperty, ink);
        row.Mark.Kind = kind;
        row.Mark.SetResourceReference(AppIcon.ForegroundProperty, ink);
        row.Mark.RenderTransformOrigin = new(.5, .5);
        var rotation = new RotateTransform();
        row.Mark.RenderTransform = rotation;
        if (state == CodexScanState.Checking && SystemParameters.ClientAreaAnimation)
            rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, System.TimeSpan.FromSeconds(1))
            { RepeatBehavior = RepeatBehavior.Forever });
    }

    private static CodexScanCheck Group(Issue issue) => issue.Key switch
    {
        "connection" or "proxy" => CodexScanCheck.Network,
        "executable" or "config" => CodexScanCheck.Runtime,
        "account" => CodexScanCheck.Account,
        "home" or "catalog" or "project-config" => CodexScanCheck.Workspaces,
        _ when issue.Ipv6 is not null => CodexScanCheck.Network,
        _ when issue.Key.StartsWith("folder:", System.StringComparison.Ordinal) => CodexScanCheck.Workspaces,
        _ => CodexScanCheck.System
    };
}

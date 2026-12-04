using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Text.RegularExpressions;
using RimWise.Core;
using RimWise.Desktop.Presentation;

namespace RimWise.Desktop.Views;

public partial class OrderIssuesWindow : Window
{
    private readonly MainViewModel viewModel;
    private readonly Action<DiagnosticRow, string> locate;
    private readonly ListCollectionView issues;
    private DiagnosticSeverity severity;

    public OrderIssuesWindow(MainViewModel viewModel, Action<DiagnosticRow, string> locate)
    {
        InitializeComponent();
        this.viewModel = viewModel;
        this.locate = locate;
        issues = new ListCollectionView(new List<OrderIssueDisplayRow>());
        IssuesGrid.ItemsSource = issues;
        IssuesGrid.LoadingRow += IssuesGrid_LoadingRow;
        viewModel.Diagnostics.CollectionChanged += Diagnostics_Changed;
    }

    public void ShowSeverity(DiagnosticSeverity value)
    {
        severity = value;
        RefreshIssues();
    }

    private void Diagnostics_Changed(object? sender, NotifyCollectionChangedEventArgs e) => RefreshIssues();

    private void RefreshIssues()
    {
        var selected = IssuesGrid.SelectedItem as OrderIssueDisplayRow;
        var names = viewModel.Rows.GroupBy(row => row.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
        var entries = new List<OrderIssueDisplayRow>();
        foreach (var diagnostic in viewModel.Diagnostics.Where(row => row.Diagnostic.Severity == severity))
            entries.AddRange(CreateDisplayRows(diagnostic, entries.Count + 1, names));
        var source = (List<OrderIssueDisplayRow>)issues.SourceCollection;
        source.Clear();
        source.AddRange(entries);
        issues.Refresh();
        IssuesGrid.SelectedItem = selected is null ? null : entries.FirstOrDefault(entry =>
            ReferenceEquals(entry.Source, selected.Source)
            && entry.TargetIdentifier.Equals(selected.TargetIdentifier, StringComparison.OrdinalIgnoreCase));
        Title = $"{(severity == DiagnosticSeverity.Error ? "错误" : "警告")} · {entries.Count} 项";
        EmptyNotice.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshLocate();
    }

    internal static IReadOnlyList<OrderIssueDisplayRow> CreateDisplayRows(
        DiagnosticRow source, int firstNumber, IReadOnlyDictionary<string, string> names)
    {
        var affected = source.Diagnostic.AffectedIdentifiers
            .Append(source.Identifier)
            .Where(identifier => !string.IsNullOrWhiteSpace(identifier))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string DisplayName(string id)
        {
            var name = names.GetValueOrDefault(id, "");
            return string.IsNullOrWhiteSpace(name) || string.Equals(name.Trim(), id, StringComparison.OrdinalIgnoreCase)
                ? "相关模组" : name.Trim();
        }

        if (affected.Length > 1 && IsPairDiagnostic(source.Diagnostic.Code))
        {
            var rows = new List<OrderIssueDisplayRow>();
            var primary = affected.FirstOrDefault(id => id.Equals(source.Diagnostic.Identifier, StringComparison.OrdinalIgnoreCase))
                ?? affected[0];
            foreach (var partner in affected.Where(id => !id.Equals(primary, StringComparison.OrdinalIgnoreCase)))
            {
                rows.Add(new(source, firstNumber + rows.Count, DisplayName(primary),
                    PairMessage(source.Diagnostic.Code, primary: true, DisplayName(partner)), primary));
                rows.Add(new(source, firstNumber + rows.Count, DisplayName(partner),
                    PairMessage(source.Diagnostic.Code, primary: false, DisplayName(primary)), partner));
            }
            return rows;
        }

        if (affected.Length == 0)
            return [new(source, firstNumber, "整个排序", CleanMessage(source.Message), "")];

        return affected.Select((identifier, index) => new OrderIssueDisplayRow(
            source, firstNumber + index, DisplayName(identifier),
            SingleTargetMessage(source, affected, DisplayName), identifier)).ToArray();
    }

    private static bool IsPairDiagnostic(string code) => code is
        "CommunityLoadTopViolated" or "CommunityLoadBottomViolated" or "CommunityRuleViolated"
        or "CustomRuleViolated" or "CommunityConflict" or "DeclaredConflict";

    private static string PairMessage(string code, bool primary, string partnerName) => code switch
    {
        "CommunityLoadTopViolated" => primary
            ? $"此模组应靠前加载，但当前相对 {partnerName} 的位置不符。"
            : $"当前加载位置与 {partnerName} 应靠前加载的要求不符。",
        "CommunityLoadBottomViolated" => primary
            ? $"此模组应靠后加载，但当前相对 {partnerName} 的位置不符。"
            : $"当前加载位置与 {partnerName} 应靠后加载的要求不符。",
        "CommunityRuleViolated" or "CustomRuleViolated" => primary
            ? $"此模组应在 {partnerName} 之前加载。"
            : $"此模组应在 {partnerName} 之后加载。",
        "CommunityConflict" or "DeclaredConflict" => $"此模组与 {partnerName} 存在冲突。",
        _ => "此模组与相关模组的关系不符合要求。"
    };

    private static string SingleTargetMessage(DiagnosticRow source, IReadOnlyList<string> affected, Func<string, string> displayName)
    {
        if (source.Diagnostic.Code == "DuplicateActiveInstallation")
            return "此模组通过其他标识重复启用。";
        var message = CleanMessage(source.Message);
        foreach (var identifier in affected.OrderByDescending(value => value.Length))
            message = message.Replace(identifier, displayName(identifier), StringComparison.OrdinalIgnoreCase);
        message = Regex.Replace(message,
            @"(?<![\p{L}\p{N}_])(?=[A-Za-z0-9_.-]*[A-Za-z])(?:[A-Za-z0-9_-]+\.)+[A-Za-z0-9_-]+(?![\p{L}\p{N}_])",
            "相关模组");
        return message.Trim();
    }

    private static string CleanMessage(string message) =>
        Regex.Replace(message, @"^(?:社区规则|自定义规则|规则)(?:（[^）]*）)?：\s*", "").Trim();

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => RefreshLocate();
    private void RefreshLocate() => LocateButton.IsEnabled = IssuesGrid.SelectedItem is OrderIssueDisplayRow entry
        && entry.TargetIdentifier.Length > 0 && viewModel.Diagnostics.Contains(entry.Source);
    private void Locate_Click(object sender, RoutedEventArgs e) => LocateSelected();
    internal void LocateSelected()
    {
        if (IssuesGrid.SelectedItem is OrderIssueDisplayRow entry && viewModel.Diagnostics.Contains(entry.Source)
            && entry.TargetIdentifier.Length > 0)
            locate(entry.Source, entry.TargetIdentifier);
    }
    private void IssuesGrid_LoadingRow(object? sender, DataGridRowEventArgs e)
    {
        e.Row.MouseDoubleClick -= Issue_DoubleClick;
        e.Row.MouseDoubleClick += Issue_DoubleClick;
    }

    private void Issue_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGridRow { Item: OrderIssueDisplayRow entry }
            && ReferenceEquals(IssuesGrid.SelectedItem, entry))
            LocateSelected();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    protected override void OnClosed(EventArgs e)
    {
        viewModel.Diagnostics.CollectionChanged -= Diagnostics_Changed;
        base.OnClosed(e);
    }
}

internal sealed record OrderIssueDisplayRow(DiagnosticRow Source, int Number, string ModName, string Message, string TargetIdentifier);

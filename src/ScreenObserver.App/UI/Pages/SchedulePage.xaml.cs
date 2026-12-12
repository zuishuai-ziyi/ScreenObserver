using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;
using ScreenObserver.Core.Config;

namespace ScreenObserver.App.UI.Pages;

/// <summary>日程页：规则编辑 + 例外日。所有修改 500ms 去抖保存整个 Schedule 节。</summary>
public partial class SchedulePage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    private ScheduleConfig _draft;
    private bool _loading;

    public SchedulePage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        _draft = CloneSchedule(Host.Config.Current.Schedule);
        ExceptionsList.ItemTemplate = CreateExceptionTemplate();
        Host.Config.Subscribe(OnConfigReloaded);
        LoadRuleList(selectFirst: true);
    }

    private static ScheduleConfig CloneSchedule(ScheduleConfig source) =>
        System.Text.Json.JsonSerializer.Deserialize<ScheduleConfig>(
            System.Text.Json.JsonSerializer.Serialize(source)) ?? new ScheduleConfig();

    private void OnConfigReloaded(AppConfig config)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_saving) return;
            _draft = CloneSchedule(config.Schedule);
            LoadRuleList(selectFirst: false);
        });
    }

    private volatile bool _saving;

    private void SaveDraft()
    {
        _saving = true;
        try
        {
            var snapshot = _draft;
            SettingsSaver.SaveDebounced(this, Host, cfg => cfg.Schedule = CloneSchedule(snapshot));
        }
        finally
        {
            // clear after debounce window so external reloads don't clobber mid-edit state
            _ = System.Threading.Tasks.Task.Delay(1500).ContinueWith(_ => _saving = false);
        }
    }

    private void LoadRuleList(bool selectFirst)
    {
        _loading = true;
        try
        {
            var selected = RulesList.SelectedItem as ScheduleRule;
            RulesList.ItemsSource = null;
            RulesList.ItemsSource = _draft.Rules;
            ExceptionsList.ItemsSource = null;
            ExceptionsList.ItemsSource = _draft.Exceptions;
            if (selected is not null && _draft.Rules.Contains(selected)) RulesList.SelectedItem = selected;
            else if (selectFirst && _draft.Rules.Count > 0) RulesList.SelectedIndex = 0;
            if (RulesList.SelectedItem is null && _draft.Rules.Count > 0) RulesList.SelectedIndex = 0;
            LoadRuleFields();
            LoadExceptionFields();
        }
        finally { _loading = false; }
    }

    private ScheduleRule? SelectedRule => RulesList.SelectedItem as ScheduleRule;

    private void LoadRuleFields()
    {
        var rule = SelectedRule;
        RuleEditor.IsEnabled = rule is not null;
        if (rule is null)
        {
            RuleNameBox.Text = "";
            RuleEnabledBox.IsChecked = false;
            RulePriorityBox.Text = "0";
            foreach (var cb in WeekdayBoxes) cb.IsChecked = false;
            RuleDatesBox.Text = "";
            WindowsPanel.Children.Clear();
            RuleMonitorsBox.Text = "";
            AudioSystemBox.IsChecked = false;
            AudioMicBox.IsChecked = false;
            return;
        }

        RuleNameBox.Text = rule.Name;
        RuleEnabledBox.IsChecked = rule.Enabled;
        RulePriorityBox.Text = rule.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var cb in WeekdayBoxes)
            cb.IsChecked = rule.Weekdays.Contains(cb.Tag as string, StringComparer.OrdinalIgnoreCase);
        RuleDatesBox.Text = string.Join(Environment.NewLine, rule.Dates);
        RebuildWindows(rule);
        RuleMonitorsBox.Text = string.Join(", ", rule.Monitors);
        AudioSystemBox.IsChecked = rule.Audio.System;
        AudioMicBox.IsChecked = rule.Audio.Mic;
    }

    private System.Collections.Generic.IEnumerable<CheckBox> WeekdayBoxes
    {
        get
        {
            yield return WdMon; yield return WdTue; yield return WdWed; yield return WdThu;
            yield return WdFri; yield return WdSat; yield return WdSun;
        }
    }

    private void RebuildWindows(ScheduleRule rule)
    {
        WindowsPanel.Children.Clear();
        for (var i = 0; i < rule.Windows.Count; i++)
        {
            var window = rule.Windows[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            var fromBox = new TextBox { Width = 70, Text = window.From };
            fromBox.Tag = i;
            fromBox.TextChanged += OnWindowChanged;
            var toBox = new TextBox { Width = 70, Text = window.To, Margin = new Thickness(8, 0, 0, 0) };
            toBox.Tag = i;
            toBox.TextChanged += OnWindowChanged;
            var remove = new Button { Content = "－", Margin = new Thickness(8, 0, 0, 0), Tag = i };
            remove.Click += OnRemoveWindow;
            row.Children.Add(fromBox);
            row.Children.Add(toBox);
            row.Children.Add(remove);
            WindowsPanel.Children.Add(row);
        }
    }

    private void OnRuleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _loading = true;
        LoadRuleFields();
        _loading = false;
    }

    private void OnRuleFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var rule = SelectedRule;
        if (rule is null) return;

        if (ReferenceEquals(sender, RuleNameBox)) rule.Name = RuleNameBox.Text.Trim();
        else if (ReferenceEquals(sender, RuleEnabledBox)) rule.Enabled = RuleEnabledBox.IsChecked == true;
        else if (ReferenceEquals(sender, RulePriorityBox))
            rule.Priority = int.TryParse(RulePriorityBox.Text.Trim(), out var p) ? p : rule.Priority;
        else if (ReferenceEquals(sender, RuleDatesBox))
            rule.Dates = RuleDatesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        else if (ReferenceEquals(sender, RuleMonitorsBox))
            rule.Monitors = RuleMonitorsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(m => m.Trim()).Where(m => m.Length > 0).ToList();
        else if (ReferenceEquals(sender, AudioSystemBox)) rule.Audio.System = AudioSystemBox.IsChecked == true;
        else if (ReferenceEquals(sender, AudioMicBox)) rule.Audio.Mic = AudioMicBox.IsChecked == true;

        SaveDraft();
    }

    private void OnWeekdayChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var rule = SelectedRule;
        if (rule is null) return;

        rule.Weekdays = WeekdayBoxes.Where(cb => cb.IsChecked == true)
            .Select(cb => cb.Tag as string ?? "").Where(d => d.Length > 0).ToList();
        SaveDraft();
    }

    private void OnAddRule(object sender, RoutedEventArgs e)
    {
        var index = 1;
        while (_draft.Rules.Any(r => r.Name == "规则 " + index)) index++;
        var rule = new ScheduleRule
        {
            Name = "规则 " + index,
            Enabled = true,
            Priority = 0,
            Weekdays = [],
            Dates = [],
            Windows = [new() { From = "09:00", To = "18:00" }],
            Monitors = [],
            Audio = new() { System = true, Mic = false },
        };
        _draft.Rules.Add(rule);
        _loading = true;
        RulesList.ItemsSource = null;
        RulesList.ItemsSource = _draft.Rules;
        RulesList.SelectedItem = rule;
        _loading = false;
        LoadRuleFields();
        SaveDraft();
    }

    private void OnRemoveRule(object sender, RoutedEventArgs e)
    {
        var rule = SelectedRule;
        if (rule is null) return;
        _draft.Rules.Remove(rule);
        LoadRuleList(selectFirst: true);
        SaveDraft();
    }

    private void OnAddWindow(object sender, RoutedEventArgs e)
    {
        var rule = SelectedRule;
        if (rule is null) return;
        rule.Windows.Add(new() { From = "09:00", To = "18:00" });
        _loading = true;
        RebuildWindows(rule);
        _loading = false;
        SaveDraft();
    }

    private void OnRemoveWindow(object sender, RoutedEventArgs e)
    {
        var rule = SelectedRule;
        if (rule is null) return;
        if (sender is not Button { Tag: int index }) return;
        if (index < 0 || index >= rule.Windows.Count) return;
        rule.Windows.RemoveAt(index);
        _loading = true;
        RebuildWindows(rule);
        _loading = false;
        SaveDraft();
    }

    private void OnWindowChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;
        var rule = SelectedRule;
        if (rule is null || sender is not TextBox { Tag: int index }) return;
        if (index < 0 || index >= rule.Windows.Count) return;

        var boxes = FindWindowBoxes(index);
        if (boxes is null) return;
        rule.Windows[index].From = boxes.Value.Item1.Text.Trim();
        rule.Windows[index].To = boxes.Value.Item2.Text.Trim();

        // 边界校验：即时报错（时间窗 24h 内）
        var fromOk = Core.Scheduling.ScheduleEvaluator.TryParseTime(rule.Windows[index].From, out _);
        var toOk = Core.Scheduling.ScheduleEvaluator.TryParseTime(rule.Windows[index].To, out _);
        WindowsErrorText.Text = (fromOk, toOk) switch
        {
            (false, _) => "起始时间格式应为 HH:mm。",
            (_, false) => "结束时间格式应为 HH:mm。",
            _ => "",
        };
        if (fromOk && toOk) SaveDraft();
    }

    private (TextBox, TextBox)? FindWindowBoxes(int index)
    {
        foreach (var child in WindowsPanel.Children)
        {
            if (child is not StackPanel row) continue;
            var from = row.Children.OfType<TextBox>().FirstOrDefault(b => b.Tag is int i && i == index);
            var to = row.Children.OfType<TextBox>().Skip(1).FirstOrDefault(b => b.Tag is int i && i == index);
            if (from is not null && to is not null) return (from, to);
        }
        return null;
    }

    private void LoadExceptionFields()
    {
        // exceptions list shows "dates — note" via ItemTemplate set in ctor
        var selected = ExceptionsList.SelectedItem as ExceptionDay;
        ExceptionsList.ItemsSource = _draft.Exceptions;
        if (selected is not null && _draft.Exceptions.Contains(selected)) ExceptionsList.SelectedItem = selected;
    }

    private static System.Windows.DataTemplate CreateExceptionTemplate()
    {
        var xaml = @"<DataTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"">
            <StackPanel Orientation=""Horizontal"">
                <TextBlock Text=""{Binding Dates}"" Foreground=""{DynamicResource WarnBrush}"" />
                <TextBlock Text="" — "" Foreground=""{DynamicResource SecondaryBrush}"" />
                <TextBlock Text=""{Binding Note}"" Foreground=""{DynamicResource SecondaryBrush}"" TextTrimming=""CharacterEllipsis"" />
            </StackPanel>
        </DataTemplate>";
        var context = new System.Windows.Markup.ParserContext();
        context.XmlnsDictionary.Add("", "http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        return (System.Windows.DataTemplate)System.Windows.Markup.XamlReader.Parse(xaml, context);
    }

    private void OnExceptionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var exception = ExceptionsList.SelectedItem as ExceptionDay;
        if (exception is null) return;
        var dates = string.Join(Environment.NewLine, exception.Dates);
        var note = exception.Note ?? "";
        var dialog = new ExceptionDayDialog(dates, note)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() == true)
        {
            exception.Dates = dialog.DatesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(d => d.Trim()).Where(d => d.Length > 0).ToList();
            exception.Note = dialog.NoteBox.Text.Trim();
            _loading = true;
            ExceptionsList.ItemsSource = null;
            ExceptionsList.ItemsSource = _draft.Exceptions;
            _loading = false;
            SaveDraft();
        }
        ExceptionsList.SelectedItem = null;
    }

    private void OnAddException(object sender, RoutedEventArgs e)
    {
        var dialog = new ExceptionDayDialog("", "")
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;
        var dates = dialog.DatesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim()).Where(d => d.Length > 0).ToList();
        if (dates.Count == 0) return;
        var exception = new ExceptionDay
        {
            Dates = dates,
            Note = dialog.NoteBox.Text.Trim(),
        };
        _draft.Exceptions.Add(exception);
        _loading = true;
        ExceptionsList.ItemsSource = null;
        ExceptionsList.ItemsSource = _draft.Exceptions;
        _loading = false;
        SaveDraft();
    }

    private void OnRemoveException(object sender, RoutedEventArgs e)
    {
        var exception = ExceptionsList.SelectedItem as ExceptionDay;
        if (exception is null) return;
        _draft.Exceptions.Remove(exception);
        _loading = true;
        ExceptionsList.ItemsSource = null;
        ExceptionsList.ItemsSource = _draft.Exceptions;
        _loading = false;
        SaveDraft();
    }
}

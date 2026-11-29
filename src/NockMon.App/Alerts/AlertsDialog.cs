using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NockMon.Core.Alerts;
using NockMon.Core.Metrics;
using NockMon.Editing;
using NockMon.Monitoring;

namespace NockMon.Alerts;

/// <summary>
/// The alerts: a list (enable, state and value, edit, duplicate, delete) and the recent alerts log; one dialog whose
/// content switches to the editor and back (WinUI shows one dialog at a time). Every change is saved at once.
/// </summary>
internal sealed class AlertsDialog
{
    private readonly AlertService _alerts;
    private readonly MonitorService _monitor;
    private readonly EditorContext _context;
    private readonly ContentDialog _dialog;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<Guid, TextBlock> _states = [];
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = true, IsOpen = false };
    private AlertBook _book;
    private Func<AlertRule?>? _save; // Set while the editor is shown.

    private AlertsDialog(XamlRoot root, AlertService alerts, MonitorService monitor, EditorContext context)
    {
        _alerts = alerts;
        _monitor = monitor;
        _context = context;
        _book = alerts.Book;
        _dialog = new ContentDialog { XamlRoot = root, Title = "Alerts", DefaultButton = ContentDialogButton.Primary };
        _dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true; // Back to the list, not closed.
            if (_save?.Invoke() is { } rule)
                Commit(book => Upsert(book, rule));
        };
        _dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            ShowList();
        };
        _timer.Tick += (_, _) => UpdateStates();
        _dialog.Closed += (_, _) => _timer.Stop();
    }

    /// <summary>Opens the list, or the editor on <paramref name="prefill"/> (a new alert from a widget).</summary>
    public static async Task ShowAsync(XamlRoot root, AlertService alerts, MonitorService monitor, EditorContext context, AlertRule? prefill = null)
    {
        var dialog = new AlertsDialog(root, alerts, monitor, context);
        if (prefill is null)
            dialog.ShowList();
        else
            dialog.ShowEditor(prefill, isNew: true);
        dialog._timer.Start();
        await dialog._dialog.ShowAsync();
    }

    private static void Upsert(AlertBook book, AlertRule rule)
    {
        var index = book.Alerts.FindIndex(a => a.Id == rule.Id);
        if (index >= 0)
            book.Alerts[index] = rule;
        else
            book.Alerts.Add(rule);
    }

    /// <summary>Applies <paramref name="change"/> to a copy, saves it, and shows the list.</summary>
    private void Commit(Action<AlertBook> change)
    {
        var book = _alerts.Book; // Current, not the copy taken at opening: an agent may have changed the alerts since.
        change(book);
        if (_alerts.Save(book) is { } error)
        {
            _showError(error); // In the view on screen: the list's bar, or the editor's.
            return;
        }
        _error.IsOpen = false;
        _book = _alerts.Book;
        ShowList();
    }

    // ---- List ----

    /// <summary>Shows a save error in the current view.</summary>
    private Action<string> _showError = _ => { };

    private void ShowList()
    {
        _save = null;
        _showError = message => (_error.Message, _error.IsOpen) = (message, true);
        _states.Clear();
        _dialog.PrimaryButtonText = "";
        _dialog.SecondaryButtonText = "";
        _dialog.CloseButtonText = "Close";
        _dialog.Title = "Alerts";

        var panel = new StackPanel { Spacing = 8, MinWidth = 480 };
        var add = new Button { Content = "Add alert" };
        add.Click += (_, _) => ShowEditor(NewRule(), isNew: true);
        var about = Core.Help.Docs.Alerts;
        panel.Children.Add(new Expander
        {
            Header = new TextBlock { Text = about.Summary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) },
            Content = Help.DocView.Render(about.Details),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        });
        panel.Children.Add(add);
        if (_error.Parent is Panel previous)
            previous.Children.Remove(_error); // Still in the list view being replaced: XAML allows one parent.
        panel.Children.Add(_error);
        if (_book.Alerts.Count == 0)
            panel.Children.Add(new TextBlock { Text = "No alert yet.", Opacity = 0.7, Margin = new Thickness(0, 4, 0, 4) });
        foreach (var rule in _book.Alerts)
            panel.Children.Add(Row(rule));
        panel.Children.Add(LogView());
        _dialog.Content = new ScrollViewer { Content = panel, MaxHeight = 640, Padding = new Thickness(0, 0, 16, 0) };
        UpdateStates();
    }

    private AlertRule NewRule()
    {
        var source = new SystemSeries(SystemMetric.PhysicalUsed);
        return new AlertRule { Source = source, Threshold = 50.0 * 1024 * 1024 * 1024, ForSeconds = AlertRule.DefaultHoldSeconds(source) };
    }

    private Grid Row(AlertRule rule)
    {
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var enabled = new ToggleSwitch { IsOn = rule.Enabled, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(enabled, "Enabled");
        enabled.Toggled += (_, _) =>
        {
            if (enabled.IsOn == rule.Enabled)
                return;
            if (enabled.IsOn && rule.Check() is { } problem)
            {
                enabled.IsOn = false;
                _error.Message = problem;
                _error.IsOpen = true;
                return;
            }
            Commit(book => book.Alerts.First(a => a.Id == rule.Id).Enabled = enabled.IsOn);
        };
        row.Children.Add(enabled);

        var state = new TextBlock { FontSize = 12, Opacity = 0.8 };
        _states[rule.Id] = state;
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = AlertService.Title(rule), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = Summary(rule), FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap },
                state,
            },
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(IconButton("", "Edit", () => ShowEditor(AlertStore.Clone(new AlertBook { Alerts = [rule] }).Alerts[0], isNew: false)));
        buttons.Children.Add(IconButton("", "Duplicate", () =>
        {
            var copy = AlertStore.Clone(new AlertBook { Alerts = [rule] }).Alerts[0];
            copy.Id = Guid.NewGuid();
            copy.Name = $"{AlertService.Title(rule)} (copy)";
            ShowEditor(copy, isNew: true);
        }));
        buttons.Children.Add(IconButton("", "Delete", () => Commit(book => book.Alerts.RemoveAll(a => a.Id == rule.Id))));
        Grid.SetColumn(buttons, 2);
        row.Children.Add(buttons);
        return row;
    }

    private static Button IconButton(string glyph, string name, Action click)
    {
        var button = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Padding = new Thickness(8, 6, 8, 6) };
        ToolTipService.SetToolTip(button, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>"Below 3 % · after 0 s · Windows, sound · critical".</summary>
    private string Summary(AlertRule rule)
    {
        if (rule.Check() is { } problem)
            return problem;
        var channels = rule.Channels.Count == 0 ? "no channel" : string.Join(", ", rule.Channels.Select(ChannelName)).ToLowerInvariant();
        var mode = rule.Mode switch
        {
            AlertValueMode.Average => $"Average over {AlertService.Minutes(rule.EffectiveWindowMinutes)} ",
            AlertValueMode.Projected => $"Heading in {AlertService.Minutes(rule.HorizonMinutes)} ",
            _ => "",
        };
        return $"{mode}{(rule.Condition == AlertCondition.Above ? (mode.Length > 0 ? "above" : "Above") : (mode.Length > 0 ? "below" : "Below"))} {_alerts.FormatValue(rule, rule.Threshold)}" +
               $"{(rule.Reference is null ? "" : " of " + rule.Reference.DefaultLabel)} · after {rule.ForSeconds} s · {channels} · {rule.Severity.ToString().ToLowerInvariant()}";
    }

    private static string ChannelName(AlertChannel channel) => channel switch
    {
        AlertChannel.InApp => "In-app",
        AlertChannel.Windows => "Windows notification",
        AlertChannel.Sound => "Sound",
        _ => channel.ToString(),
    };

    private void UpdateStates()
    {
        foreach (var status in _alerts.Status())
        {
            if (!_states.TryGetValue(status.Id, out var text) || _book.Alerts.FirstOrDefault(a => a.Id == status.Id) is not { } rule)
                continue;
            var value = _alerts.FormatValue(rule, status.Value);
            (text.Text, text.Foreground) = status.State switch
            {
                AlertState.Firing => ($"Firing since {status.Since?.ToLocalTime():HH:mm:ss} · now {value}", Brush("SystemFillColorCriticalBrush")),
                AlertState.Pending => ($"Pending · now {value}", Brush("SystemFillColorCautionBrush")),
                _ when !rule.Enabled => ("Disabled", Brush("TextFillColorSecondaryBrush")),
                _ => ($"Normal · now {value}", Brush("TextFillColorSecondaryBrush")),
            };
        }
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private Expander LogView()
    {
        var entries = _alerts.Log.Entries;
        var list = new StackPanel { Spacing = 6 };
        foreach (var entry in entries.Take(100))
        {
            list.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Text = $"{entry.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}  {entry.Name}{(entry.Kind == AlertEventKind.Resolved ? " (resolved)" : "")}: {entry.Message}",
                Foreground = entry.Kind == AlertEventKind.Resolved ? Brush("TextFillColorSecondaryBrush")
                    : entry.Severity == AlertSeverity.Critical ? Brush("SystemFillColorCriticalBrush")
                    : entry.Severity == AlertSeverity.Warning ? Brush("SystemFillColorCautionBrush") : Brush("TextFillColorPrimaryBrush"),
            });
        }
        if (entries.Count == 0)
            list.Children.Add(new TextBlock { Text = "Nothing yet.", Opacity = 0.7, FontSize = 12 });
        else
        {
            var clear = new Button { Content = "Clear the log", Margin = new Thickness(0, 4, 0, 0) };
            clear.Click += (_, _) =>
            {
                _alerts.Log.Clear();
                ShowList();
            };
            list.Children.Add(clear);
        }
        return new Expander
        {
            Header = $"Recent alerts ({entries.Count})", Content = list, IsExpanded = entries.Count > 0 && _book.Alerts.Count > 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0),
        };
    }

    // ---- Editor ----

    private void ShowEditor(AlertRule rule, bool isNew)
    {
        _dialog.Title = isNew ? "New alert" : "Edit alert";
        _dialog.PrimaryButtonText = "Save";
        _dialog.SecondaryButtonText = "Back";
        _dialog.CloseButtonText = "Close";
        var panel = new StackPanel { Spacing = 10, MinWidth = 480 };

        var name = new TextBox { Header = "Name", Text = rule.Name, PlaceholderText = "Automatic (the metric's name)" };
        panel.Children.Add(name);

        panel.Children.Add(Section("Metric"));
        var source = new SeriesEditor(rule.Source ?? new SystemSeries(SystemMetric.Cpu), null, null, _context, showLabelAndColor: false);
        panel.Children.Add(source);
        panel.Children.Add(Hint("Processes: the sum over every process matching the name pattern (one application: its name)."));

        var percent = new CheckBox { Content = "As a percentage of another metric", IsChecked = rule.Reference is not null };
        var reference = new SeriesEditor(rule.Reference ?? rule.Source ?? new SystemSeries(SystemMetric.CommitLimit), null, null, _context, showLabelAndColor: false)
        {
            Visibility = rule.Reference is null ? Visibility.Collapsed : Visibility.Visible,
        };
        panel.Children.Add(percent);
        panel.Children.Add(reference);

        panel.Children.Add(Section("Condition"));
        var condition = new ComboBox { Header = "When the value is", MinWidth = 140 };
        condition.Items.Add(new ComboBoxItem { Content = "Above", Tag = AlertCondition.Above });
        condition.Items.Add(new ComboBoxItem { Content = "Below", Tag = AlertCondition.Below });
        condition.SelectedIndex = rule.Condition == AlertCondition.Above ? 0 : 1;
        var threshold = new NumberBox { Header = "Threshold", MinWidth = 140, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var unit = new ComboBox { Header = "Unit", MinWidth = 140 };
        var hysteresis = new NumberBox
        {
            Header = "Clears past the threshold by", PlaceholderText = "auto (5 %)", MinWidth = 180,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Minimum = 0,
        };
        var mode = new ComboBox { Header = "Compare", MinWidth = 180 };
        mode.Items.Add(new ComboBoxItem { Content = "The latest value", Tag = AlertValueMode.Latest });
        mode.Items.Add(new ComboBoxItem { Content = "The average over", Tag = AlertValueMode.Average });
        mode.Items.Add(new ComboBoxItem { Content = "Where the trend leads in", Tag = AlertValueMode.Projected });
        // By tag, not index: an undefined mode in the file (disabled by repair) opens as the latest value.
        mode.SelectedItem = mode.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (AlertValueMode)i.Tag == rule.Mode) ?? mode.Items[0];
        var window = new NumberBox
        {
            Header = "Window (minutes)", Minimum = 1, Maximum = AlertRule.MaxMinutes, MinWidth = 140,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var horizon = new NumberBox
        {
            Header = "Ahead (minutes)", Value = rule.HorizonMinutes, Minimum = 1, Maximum = AlertRule.MaxMinutes, MinWidth = 140,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var modeHint = Hint("");
        var windowTouched = rule.WindowMinutes is not null;
        window.Value = rule.WindowMinutes ?? (rule.Mode == AlertValueMode.Latest ? AlertRule.DefaultAverageMinutes : rule.EffectiveWindowMinutes);
        window.ValueChanged += (_, _) => windowTouched = true;
        void ShowMode()
        {
            var m = (AlertValueMode)((ComboBoxItem)mode.SelectedItem).Tag;
            window.Visibility = m == AlertValueMode.Latest ? Visibility.Collapsed : Visibility.Visible;
            horizon.Visibility = m == AlertValueMode.Projected ? Visibility.Visible : Visibility.Collapsed;
            if (!windowTouched && m != AlertValueMode.Latest)
            {
                window.Value = m == AlertValueMode.Average ? AlertRule.DefaultAverageMinutes : AlertRule.DefaultTrendMinutes;
                windowTouched = false;
            }
            modeHint.Text = m switch
            {
                AlertValueMode.Average => "Sustained load, not spikes: the average of the window's samples.",
                AlertValueMode.Projected => "Before it happens: the trend of the window (a straight line through its samples), read that far ahead. " +
                                            "\"C: full within 3 hours\": free space, below 0, 180 minutes ahead.",
                _ => "",
            };
            modeHint.Visibility = m == AlertValueMode.Latest ? Visibility.Collapsed : Visibility.Visible;
        }
        mode.SelectionChanged += (_, _) => ShowMode();
        ShowMode();
        panel.Children.Add(Row(mode, window, horizon));
        panel.Children.Add(modeHint);
        panel.Children.Add(Row(condition, threshold, unit));
        panel.Children.Add(Row(hysteresis));

        IReadOnlyList<ThresholdUnit> units = [];
        var currentUnit = new ThresholdUnit("", 1);
        // Shows a base value in the best unit of the current metric (or as a percentage).
        void FillUnits(double thresholdBase, double? hysteresisBase)
        {
            var series = source.Build(out _);
            units = percent.IsChecked == true
                ? [new ThresholdUnit("%", 1)]
                : AlertUnits.For(series?.Unit ?? MetricUnit.Count, _monitor.CpuScale, _monitor.LogicalProcessors);
            currentUnit = AlertUnits.Best(units, thresholdBase);
            unit.Items.Clear();
            foreach (var u in units)
                unit.Items.Add(new ComboBoxItem { Content = u.Label.Length == 0 ? "(none)" : u.Label, Tag = u });
            unit.SelectedItem = unit.Items.Cast<ComboBoxItem>().First(i => ((ThresholdUnit)i.Tag).Label == currentUnit.Label);
            unit.IsEnabled = units.Count > 1;
            threshold.Value = Math.Round(thresholdBase / currentUnit.Factor, 3);
            hysteresis.Value = hysteresisBase is { } h ? Math.Round(h / currentUnit.Factor, 3) : double.NaN;
        }
        double ToBase(NumberBox box) => double.IsNaN(box.Value) ? double.NaN : box.Value * currentUnit.Factor;
        unit.SelectionChanged += (_, _) =>
        {
            if (unit.SelectedItem is ComboBoxItem { Tag: ThresholdUnit selected } && selected != currentUnit)
            {
                // Same quantity, other unit: the entered numbers are converted.
                var (t, h) = (ToBase(threshold), ToBase(hysteresis));
                currentUnit = selected;
                threshold.Value = double.IsNaN(t) ? double.NaN : Math.Round(t / selected.Factor, 3);
                hysteresis.Value = double.IsNaN(h) ? double.NaN : Math.Round(h / selected.Factor, 3);
            }
        };
        FillUnits(rule.Threshold, rule.Hysteresis);
        // The numbers shown are rounded: saved untouched, the rule keeps its exact values (else a firing alert would start over).
        var (shownThreshold, shownHysteresis, exact) = (threshold.Value, hysteresis.Value, true);
        unit.SelectionChanged += (_, _) => exact = false;

        panel.Children.Add(Section("Timing"));
        var holdTouched = !isNew;
        var hold = new NumberBox
        {
            Header = "For at least (seconds)", Value = rule.ForSeconds, Minimum = 0, Maximum = 86_400, MinWidth = 160,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        hold.ValueChanged += (_, _) => holdTouched = true;
        var repeat = new NumberBox
        {
            Header = "Repeat every (minutes, 0 = once)", Value = rule.RepeatMinutes, Minimum = 0, Maximum = 10_080, MinWidth = 200,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var resolved = new ToggleSwitch { Header = "Notify when back to normal", IsOn = rule.NotifyResolved };
        panel.Children.Add(Row(hold, repeat, resolved));

        source.Changed += () =>
        {
            // Another metric: its own units, the number typed kept and read in the new metric's first unit (50 GiB → 50 °C,
            // not 5e10 °C), its default hold time.
            exact = false;
            var typed = double.IsNaN(threshold.Value) ? 0 : threshold.Value;
            FillUnits(0, null);
            threshold.Value = typed;
            if (!holdTouched && source.Build(out _) is { } s)
            {
                hold.Value = AlertRule.DefaultHoldSeconds(s);
                holdTouched = false;
            }
        };
        percent.Checked += (_, _) =>
        {
            exact = false;
            reference.Visibility = Visibility.Visible;
            FillUnits(Math.Clamp(ToBase(threshold) is var v && !double.IsNaN(v) ? v : 10, 0, 100), null);
        };
        percent.Unchecked += (_, _) =>
        {
            exact = false;
            reference.Visibility = Visibility.Collapsed;
            FillUnits(0, null);
        };

        panel.Children.Add(Section("Delivery"));
        var severity = new ComboBox { Header = "Severity", MinWidth = 140 };
        foreach (var s in Enum.GetValues<AlertSeverity>())
            severity.Items.Add(new ComboBoxItem { Content = s.ToString(), Tag = s });
        severity.SelectedIndex = (int)rule.Severity;
        var channels = Enum.GetValues<AlertChannel>()
            .Select(c => new CheckBox { Content = ChannelName(c), Tag = c, IsChecked = rule.Channels.Contains(c), MinWidth = 0, Margin = new Thickness(0, 0, 16, 0) })
            .ToArray();
        var channelRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var box in channels)
            channelRow.Children.Add(box);
        panel.Children.Add(Row(severity, channelRow));
        panel.Children.Add(Hint($"Windows notifications appear in the notification center (Do not disturb holds them). No sound over a full-screen game or app or a presentation, except for critical alerts. At most {AlertService.MaxNotificationsPerMinute} notifications and sounds a minute; beyond, alerts only go to the log."));

        _states.Clear(); // The list's live states: not refreshed behind the editor.
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        _showError = message => (error.Message, error.IsOpen) = (message, true);
        var test = new Button { Content = "Test" };
        ToolTipService.SetToolTip(test, "Delivers a sample of this alert through the selected channels, with the current value.");
        panel.Children.Add(test);
        panel.Children.Add(error);

        // Builds the edited rule, or shows why it can't be.
        AlertRule? Build()
        {
            error.IsOpen = false;
            string? problem = null;
            var built = new AlertRule
            {
                Id = rule.Id,
                Enabled = rule.Enabled || isNew,
                Name = name.Text.Trim(),
                Source = source.Build(out var sourceError),
                Reference = percent.IsChecked == true ? reference.Build(out problem) : null,
                Condition = (AlertCondition)((ComboBoxItem)condition.SelectedItem).Tag,
                Mode = (AlertValueMode)((ComboBoxItem)mode.SelectedItem).Tag,
                Threshold = exact && threshold.Value.Equals(shownThreshold) ? rule.Threshold : ToBase(threshold),
                Hysteresis = exact && hysteresis.Value.Equals(shownHysteresis) ? rule.Hysteresis
                    : double.IsNaN(hysteresis.Value) ? null : ToBase(hysteresis),
                ForSeconds = double.IsNaN(hold.Value) ? 0 : (int)hold.Value,
                RepeatMinutes = double.IsNaN(repeat.Value) ? 0 : (int)repeat.Value,
                NotifyResolved = resolved.IsOn,
                Severity = (AlertSeverity)((ComboBoxItem)severity.SelectedItem).Tag,
                Channels = channels.Where(c => c.IsChecked == true).Select(c => (AlertChannel)c.Tag).ToList(),
            };
            // Untouched window: none stored, the mode's default applies (as an agent's rule has it). Horizon: only a projection's.
            built.WindowMinutes = built.Mode == AlertValueMode.Latest || !windowTouched || double.IsNaN(window.Value) ? null : (int)window.Value;
            built.HorizonMinutes = built.Mode != AlertValueMode.Projected ? rule.HorizonMinutes
                : double.IsNaN(horizon.Value) ? AlertRule.DefaultHorizonMinutes : (int)horizon.Value;
            problem = sourceError ?? problem ?? built.Check() ?? (built.Channels.Count == 0 ? "Choose at least one way to be alerted." : null);
            if (problem is null)
                return built;
            error.Message = problem;
            error.IsOpen = true;
            return null;
        }
        test.Click += (_, _) =>
        {
            if (Build() is { } built)
                _alerts.Test(built);
        };
        _save = Build;
        _dialog.Content = new ScrollViewer { Content = panel, MaxHeight = 640, Padding = new Thickness(0, 0, 16, 0) };
    }

    private static TextBlock Section(string text) => new()
    {
        Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0),
    };

    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };

    private static WrapPanel Row(params UIElement[] children)
    {
        var row = new WrapPanel();
        foreach (var child in children)
            row.Children.Add(child);
        return row;
    }
}

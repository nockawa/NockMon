using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NockMon.Alerts;
using NockMon.Core.Alerts;
using NockMon.Core.Layout;

namespace NockMon;

/// <summary>Alerts: the service, the toolbar button (critical color while one fires), the alert bar, the dialog.</summary>
public sealed partial class MainWindow
{
    private AlertService? _alerts;
    private Brush? _alertsIconDefault;
    private int _alertsFiring;

    private void SetUpAlerts()
    {
        _alerts = new AlertService(_monitor, DispatcherQueue, _tray, () => _session.Settings.AgentLayoutChanges);
        _alerts.AgentChanged += ShowAgentAlertChange;
        _alerts.InAppRaised += ShowAlert;
        _alerts.RulesChanged += UpdateWatchedPatterns;
        _alerts.NotificationClicked += () =>
        {
            ShowFromTray();
            OpenAlerts(null);
        };
        _alertsIconDefault = AlertsIcon.Foreground;
        Board.AlertRequested += CreateAlert;
        Widgets.ProcessMenu.AlertRequested += (name, field) => CreateAlert(new Core.Metrics.ProcessSeries(field, name));
        Closed += (_, _) => _alerts.Dispose();
    }

    /// <summary>The series the alerts read: their processes, GPU engines and folders are sampled like a layout's.</summary>
    private IEnumerable<Core.Metrics.SeriesRef> AlertSeries => _alerts?.Series ?? [];

    private void ShowAlert(AlertLogEntry entry)
    {
        AlertInfo.Severity = entry.Kind == AlertEventKind.Resolved ? InfoBarSeverity.Success : entry.Severity switch
        {
            AlertSeverity.Critical => InfoBarSeverity.Error,
            AlertSeverity.Warning => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational,
        };
        AlertInfo.Title = entry.Name + (entry.Kind == AlertEventKind.Resolved ? " (resolved)" : "");
        AlertInfo.Message = $"{entry.Time.ToLocalTime():HH:mm:ss}  {entry.Message}";
        var show = new Button { Content = "Alerts…" };
        show.Click += (_, _) => OpenAlerts(null);
        AlertInfo.ActionButton = show;
        AlertInfo.IsOpen = true;
    }

    /// <summary>
    /// An agent changed the alerts: said with an undo, which restores the alerts before only if nothing changed them since.
    /// On the general bar: an alert firing later must not take the undo away.
    /// </summary>
    private void ShowAgentAlertChange(string client, string change, AlertBook before, string after)
    {
        ShowInfo(InfoBarSeverity.Informational, $"AI agent '{client}'", change[..1].ToUpperInvariant() + change[1..] + ".");
        var undo = new Button { Content = "Undo" };
        undo.Click += (_, _) =>
        {
            Info.IsOpen = false;
            if (_alerts?.Undo(before, after) is { } error)
                ShowInfo(InfoBarSeverity.Warning, "Alerts", error);
        };
        Info.ActionButton = undo;
    }

    /// <summary>Called on each monitor tick: the toolbar icon shows whether an alert is firing.</summary>
    private void UpdateAlertsIcon()
    {
        var firing = _alerts?.FiringCount ?? 0;
        if (firing == _alertsFiring)
            return;
        _alertsFiring = firing;
        AlertsIcon.Foreground = firing > 0 ? (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] : _alertsIconDefault;
        ToolTipService.SetToolTip(AlertsButton, firing > 0
            ? $"Alerts: {firing} firing"
            : "Alerts: conditions on any metric, delivered in the app, as Windows notifications or sounds");
    }

    /// <summary>Opens the editor on a suggested alert for <paramref name="series"/>, from its current value.</summary>
    private void CreateAlert(Core.Metrics.SeriesRef series)
    {
        var latest = _monitor.Engine.Read(series, static (s, _, history) => AlertEngine.Latest(history, new AlertRule { Source = s }));
        OpenAlerts(AlertSuggestions.For(series, latest));
    }

    private void OnAlertsClick(object sender, RoutedEventArgs e) => OpenAlerts(null);

    private bool _alertsOpen;

    private async void OpenAlerts(AlertRule? prefill)
    {
        if (_alerts is null || Content.XamlRoot is null)
            return;
        if (_alertsOpen)
        {
            if (prefill is not null)
                ShowInfo(InfoBarSeverity.Informational, "Alerts", "The Alerts dialog is open: add the alert there.");
            return;
        }
        _alertsOpen = true;
        try
        {
            await AlertsDialog.ShowAsync(Content.XamlRoot, _alerts, _monitor, EditorContext(), prefill);
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Another dialog is open: WinUI shows one at a time.
            ShowInfo(InfoBarSeverity.Informational, "Alerts", "Close the open dialog first.");
        }
        finally
        {
            _alertsOpen = false;
        }
    }
}

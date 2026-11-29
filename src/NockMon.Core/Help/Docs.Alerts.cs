namespace NockMon.Core.Help;

public static partial class Docs
{
    /// <summary>The alerts, as the Alerts dialog explains them.</summary>
    public static Doc Alerts { get; } = new("Alerts",
        "Conditions on any metric, checked after each sample; delivered in the app, as a Windows notification or a sound.",
        """
        An alert watches one metric for the whole machine (not per layout): any series a chart can show, plugins' included. The value is the metric's latest sample (or its average or trend, below), or that sample as a **percentage of another metric**: free space of a drive as a percentage of its capacity, available memory as a percentage of the total.

        - **Compare**: the latest value, the **average over** a window (sustained load, not spikes), or **where the trend leads**: a straight line through the window's samples, read some minutes ahead ("C: full within 3 hours": free space, below 0, 180 minutes ahead). A window the history doesn't cover for 80 % yet gives no value; the history holds an hour by default (Settings), so a longer window never fires.

        - **For at least**: the condition must hold this long before the alert fires (spikes are ignored). Default 10 s; none for disk space, drive temperatures and folders, read every few seconds already.
        - **Clears past the threshold by**: the alert ends once the value is back this far (5 % of the threshold when empty), so a value hovering around the threshold doesn't notify again and again.
        - **Repeat every**: notify again while it keeps firing; 0 notifies once per episode.
        - **Processes**: the sum over every process matching the name pattern, as charts do; a plain name (`chrome`) is one application.
        - A value that can't be read (drive unplugged, plugin not loaded) changes nothing. A process that isn't running counts as 0, as on charts.

        Windows notifications go to the notification center (Do not disturb holds them). No sound over a full-screen game or app or a presentation, except for critical alerts (Do not disturb holds notifications, not this sound). At most 10 notifications and sounds a minute: beyond, alerts only go to the log. Right-click a value, chart or drive space widget, or a process row, to create an alert on what it shows.
        """);
}

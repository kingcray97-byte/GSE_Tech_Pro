using System.Globalization;
using GseTechPro.App.ViewModels;
using GseTechPro.Core.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace GseTechPro.App.Controls;

/// <summary>
/// Confirmation for a module reset or actuator test on a real vehicle (ADR-017 §8): full safety text, what the host read on the
/// vehicle, a checklist that must be ticked, the bytes, and a button that has to be held for 2 seconds (finger,
/// glove, mouse, or the Space key).
/// </summary>
internal static class RealTestDialog
{
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(2);

    /// <summary>The ticked checklist ids, or null when cancelled.</summary>
    public static async Task<IReadOnlyList<string>?> ShowAsync(XamlRoot root, OnboardTestRow row, PrepareWriteResult prepared)
    {
        var touch = (double)Application.Current.Resources["MinTouchSize"];
        var content = new StackPanel { Spacing = 10 };
        var isTest = row.Actuator is not null;
        content.Children.Add(Text(isTest ? "This moves or switches real parts." : "This changes the state of a real module.", bold: true));
        if (prepared.MaxDurationSeconds is { } limit)
            content.Children.Add(Text($"It runs until you press Stop Test, and stops by itself after {limit} seconds at the latest."));
        foreach (var warning in prepared.Warnings)
            content.Children.Add(Text(warning));

        content.Children.Add(Text("Module and vehicle", bold: true));
        content.Children.Add(Text($"{row.PackageEcu?.Name} — {row.PackageName}"));
        if (!string.IsNullOrWhiteSpace(row.MatchNote))
            content.Children.Add(Text(row.MatchNote));
        content.Children.Add(Text($"VIN: {(string.IsNullOrWhiteSpace(prepared.Vin) ? "not read" : prepared.Vin)}"));
        foreach (var reading in prepared.Readings)
            content.Children.Add(Text(string.Create(CultureInfo.CurrentCulture, $"{reading.Name}: {reading.Value:0.#} {reading.Unit}")));

        content.Children.Add(Text("Confirm each point", bold: true));
        var boxes = prepared.Checklist.Select(item => new CheckBox
        {
            Content = Text(item.Text), Tag = item.Id, MinHeight = touch,
            // The box is centred in the row; by default its text sits at the top.
            VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 0, 0),
        }).ToList();
        foreach (var box in boxes)
        {
            AutomationProperties.SetName(box, ((TextBlock)box.Content).Text);
            content.Children.Add(box);
        }

        content.Children.Add(Text($"Request: {Convert.ToHexString(Convert.FromBase64String(prepared.PayloadBase64))}"));

        var progress = new ProgressBar { Minimum = 0, Maximum = 1 };
        var hold = new Button
        {
            Content = isTest ? "Hold for 2 seconds to start the test" : "Hold for 2 seconds to reset", MinHeight = touch, IsEnabled = boxes.Count == 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetHelpText(hold, "Tick every point first. Then hold the button, or hold the Space key, for 2 seconds.");

        var layout = new Grid { RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroll = new ScrollViewer { MaxHeight = 380, Content = content, Padding = new Thickness(0, 0, 14, 0) };
        Grid.SetRow(progress, 1);
        Grid.SetRow(hold, 2);
        layout.Children.Add(scroll);
        layout.Children.Add(progress);
        layout.Children.Add(hold);

        var dialog = new ContentDialog
        {
            Title = $"{(isTest ? "Start test" : "Reset module")}: {row.Name}{(prepared.IsSimulated ? " (SIMULATED)" : "")}",
            Content = layout,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        MainWindow.UseTouchButtons(dialog);

        var confirmed = false;
        var started = 0L;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            var held = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            progress.Value = Math.Min(1, held / HoldTime);
            if (held < HoldTime)
                return;
            timer.Stop();
            confirmed = true;
            dialog.Hide();
        };
        // IsPressed follows a finger, the mouse and the Space key alike, and drops when the finger slides off.
        hold.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, (_, _) =>
        {
            if (hold.IsPressed)
            {
                started = System.Diagnostics.Stopwatch.GetTimestamp();
                timer.Start();
            }
            else
            {
                timer.Stop();
                progress.Value = 0;
            }
        });
        void Update(object sender, RoutedEventArgs e) => hold.IsEnabled = boxes.All(b => b.IsChecked == true);
        foreach (var box in boxes)
        {
            box.Checked += Update;
            box.Unchecked += Update;
        }

        await dialog.ShowAsync();
        timer.Stop();
        return confirmed ? boxes.Select(b => (string)b.Tag).ToList() : null;
    }

    private static TextBlock Text(string text, bool bold = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };
}

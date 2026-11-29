using DeskBox.Models;
using DeskBox.ViewModels;
using DeskBox.Services.Calendar;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace DeskBox.Controls.WidgetContents;

/// <summary>
/// Event editor for the Glance calendar, built in code so it needs no XAML changes.
/// Writes go through <see cref="CalDavCalendarSyncService"/> via the view model: the sync
/// layer owns etag/If-Match handling and turns a 412 into a conflict report instead of
/// overwriting whatever another client wrote.
/// </summary>
public sealed partial class GlanceWidgetContent
{
    /// <summary>Opens the editor for a new event on <paramref name="date"/>, or for an existing row.</summary>
    private async Task ShowEventEditorAsync(DateOnly date, GlanceAgendaItem? item)
    {
        if (!_viewModel.IsCalDavAvailable)
        {
            return;
        }

        string? uid = item is null ? null : GlanceWidgetViewModel.CalDavUidOf(item);
        IcsCalendarEvent? existing = uid is null ? null : _viewModel.FindCalDavEvent(uid);

        DateTimeOffset start = existing?.StartsAt.ToLocalTime()
            ?? new DateTimeOffset(date.ToDateTime(new TimeOnly(9, 0)), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today));
        DateTimeOffset end = existing?.EndsAt.ToLocalTime() ?? start.AddHours(1);
        bool allDay = existing?.IsAllDay ?? false;

        var title = new TextBox
        {
            Header = "标题",
            Text = existing?.Summary ?? string.Empty,
            PlaceholderText = "要做什么",
            AcceptsReturn = false,
        };
        var datePicker = new DatePicker
        {
            Header = "日期",
            Date = new DateTimeOffset(start.Date, TimeSpan.Zero),
        };
        var startPicker = new TimePicker
        {
            Header = "开始",
            ClockIdentifier = "24HourClock",
            Time = start.TimeOfDay,
        };
        var endPicker = new TimePicker
        {
            Header = "结束",
            ClockIdentifier = "24HourClock",
            Time = end.TimeOfDay,
        };
        var allDaySwitch = new ToggleSwitch
        {
            Header = "全天",
            IsOn = allDay,
            OnContent = "是",
            OffContent = "否",
        };
        var location = new TextBox
        {
            Header = "地点",
            Text = existing?.Location ?? string.Empty,
        };
        var description = new TextBox
        {
            Header = "备注",
            Text = existing?.Description ?? string.Empty,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            Height = 64,
        };

        var timeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        timeRow.Children.Add(startPicker);
        timeRow.Children.Add(endPicker);

        var panel = new StackPanel { Spacing = 10, MinWidth = 300 };
        panel.Children.Add(title);
        panel.Children.Add(datePicker);
        panel.Children.Add(allDaySwitch);
        panel.Children.Add(timeRow);
        panel.Children.Add(location);
        panel.Children.Add(description);

        void ApplyAllDayVisibility()
        {
            timeRow.Visibility = allDaySwitch.IsOn ? Visibility.Collapsed : Visibility.Visible;
        }

        allDaySwitch.Toggled += (_, _) => ApplyAllDayVisibility();
        ApplyAllDayVisibility();

        var dialog = new ContentDialog
        {
            Title = existing is null ? "新建事件" : "编辑事件",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            SecondaryButtonText = existing is null ? null : "删除",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[Glance] 事件编辑器打开失败: {ex.Message}");
            return;
        }

        if (result == ContentDialogResult.None)
        {
            return;
        }

        if (result == ContentDialogResult.Secondary && uid is not null)
        {
            await _viewModel.DeleteCalDavEventAsync(uid);
            return;
        }

        string summary = title.Text.Trim();
        if (summary.Length == 0)
        {
            summary = existing?.Summary ?? "(无标题)";
        }

        bool isAllDay = allDaySwitch.IsOn;
        DateOnly pickedDate = DateOnly.FromDateTime(datePicker.Date.Date);
        DateTimeOffset newStart;
        DateTimeOffset newEnd;
        if (isAllDay)
        {
            newStart = new DateTimeOffset(pickedDate.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today));
            newEnd = newStart.AddDays(1);
        }
        else
        {
            TimeSpan startTime = startPicker.Time == TimeSpan.Zero && existing is not null
                ? start.TimeOfDay
                : startPicker.Time;
            TimeSpan endTime = endPicker.Time;
            newStart = new DateTimeOffset(pickedDate.ToDateTime(TimeOnly.FromTimeSpan(startTime)), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today));
            newEnd = new DateTimeOffset(pickedDate.ToDateTime(TimeOnly.FromTimeSpan(endTime)), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today));
            if (newEnd <= newStart)
            {
                newEnd = newStart.AddHours(1);
            }
        }

        var edit = new CalendarEventEdit(
            Summary: summary,
            Description: description.Text.Trim(),
            Location: location.Text.Trim(),
            StartsAt: newStart,
            EndsAt: newEnd,
            IsAllDay: isAllDay);

        await _viewModel.SaveCalDavEventAsync(uid, edit);
    }
}

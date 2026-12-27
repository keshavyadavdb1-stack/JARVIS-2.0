using System;
using System.Threading;
using System.Windows;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Scheduling;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell;

public partial class EditReminderDialog : Window
{
    private readonly ReminderInfo _reminder;
    private readonly IScheduleManagement _scheduler;

    public EditReminderDialog(ReminderInfo reminder, IScheduleManagement scheduler)
    {
        InitializeComponent();
        
        _reminder = reminder ?? throw new ArgumentNullException(nameof(reminder));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));

        // Load current values
        MessageTextBox.Text = _reminder.Message;
        RecurrenceTextBox.Text = _reminder.Recurrence;
        IsEnabledCheckBox.IsChecked = _reminder.IsEnabled;
        SkipWeekendsCheckBox.IsChecked = _reminder.SkipWeekends;
        HolidayCalendarTextBox.Text = _reminder.HolidayCalendar;
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Validate message
            var message = MessageTextBox.Text?.Trim();
            if (string.IsNullOrEmpty(message))
            {
                System.Windows.MessageBox.Show("Reminder message cannot be empty.", "Validation Error", 
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            // The saved reminder: its settings that this dialog does not show (end time, nag category,
            // misfire policy) are kept.
            var existingDef = await _scheduler.GetAsync(_reminder.Id, CancellationToken.None);
            if (existingDef is null)
            {
                System.Windows.MessageBox.Show("Reminder not found.", "Error",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
                return;
            }

            // Build trigger
            ScheduleTrigger trigger;
            var recurrence = RecurrenceTextBox.Text?.Trim();
            if (!string.IsNullOrEmpty(recurrence) && recurrence == existingDef.Trigger.Recurrence?.CronExpression)
            {
                trigger = existingDef.Trigger;
            }
            else if (!string.IsNullOrEmpty(recurrence))
            {
                // Validate cron expression
                try
                {
                    _ = JARVIS.Scheduling.CronExpression.Parse(recurrence, _reminder.TimeZoneId);
                    trigger = new ScheduleTrigger
                    {
                        Recurrence = new RecurrenceRule(recurrence),
                        Until = existingDef.Trigger.Until
                    };
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show($"Invalid cron expression: {ex.Message}", "Validation Error",
                        System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    return;
                }
            }
            else
            {
                trigger = existingDef.Trigger;
            }

            // Build updated definition
            var updatedDefinition = existingDef with
            {
                DisplayName = $"Reminder: {message}",
                Trigger = trigger,
                HolidayCalendar = string.IsNullOrWhiteSpace(HolidayCalendarTextBox.Text) 
                    ? null 
                    : HolidayCalendarTextBox.Text.Trim(),
                SkipWeekends = SkipWeekendsCheckBox.IsChecked ?? false
            };

            // Apply modification
            var success = await _scheduler.ModifyAsync(_reminder.Id, updatedDefinition, CancellationToken.None);
            
            if (success)
            {
                // Handle enable/disable separately
                await _scheduler.EnableAsync(_reminder.Id, IsEnabledCheckBox.IsChecked ?? true, CancellationToken.None);
                
                DialogResult = true;
                Close();
            }
            else
            {
                System.Windows.MessageBox.Show("Failed to update reminder.", "Error",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Failed to save reminder: {ex.Message}", "Save Error",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

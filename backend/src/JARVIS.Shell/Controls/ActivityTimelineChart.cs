using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace JARVIS.Shell.Controls;

/// <summary>
/// Simple bar chart control for displaying hourly activity over the last 24 hours.
/// Phase 5 Track 2: Dashboard Analytics UI - Activity Timeline
/// </summary>
public sealed class ActivityTimelineChart : Canvas
{
    private const int HourCount = 24;
    private const double BarSpacing = 4;
    private const double MinBarHeight = 2;

    public static readonly DependencyProperty HourlyDataProperty =
        DependencyProperty.Register(
            nameof(HourlyData),
            typeof(List<int>),
            typeof(ActivityTimelineChart),
            new PropertyMetadata(null, OnDataChanged));

    public List<int>? HourlyData
    {
        get => (List<int>?)GetValue(HourlyDataProperty);
        set => SetValue(HourlyDataProperty, value);
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ActivityTimelineChart chart)
        {
            chart.RenderChart();
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RenderChart();
    }

    private void RenderChart()
    {
        Children.Clear();

        if (HourlyData == null || HourlyData.Count == 0 || ActualWidth <= 0 || ActualHeight <= 0)
        {
            // Show placeholder
            var placeholder = new TextBlock
            {
                Text = "No activity data yet",
                Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)),
                FontSize = 14
            };
            SetLeft(placeholder, ActualWidth / 2 - 70);
            SetTop(placeholder, ActualHeight / 2 - 10);
            Children.Add(placeholder);
            return;
        }

        // Ensure we have exactly 24 data points (pad if needed)
        var data = HourlyData.ToList();
        while (data.Count < HourCount)
            data.Add(0);

        var maxValue = data.Max();
        if (maxValue == 0)
            maxValue = 1; // Avoid division by zero

        var barWidth = (ActualWidth - (HourCount - 1) * BarSpacing) / HourCount;
        var chartHeight = ActualHeight - 30; // Leave space for labels

        // Draw bars
        for (int i = 0; i < HourCount; i++)
        {
            var value = data[i];
            var normalizedHeight = value > 0 
                ? Math.Max(MinBarHeight, (value / (double)maxValue) * chartHeight)
                : 0;

            var bar = new System.Windows.Shapes.Rectangle
            {
                Width = barWidth,
                Height = normalizedHeight,
                Fill = GetBarColor(value, maxValue),
                RadiusX = 2,
                RadiusY = 2
            };

            var x = i * (barWidth + BarSpacing);
            var y = chartHeight - normalizedHeight;

            SetLeft(bar, x);
            SetTop(bar, y);
            Children.Add(bar);

            // Add hour label every 4 hours
            if (i % 4 == 0)
            {
                var currentHour = (DateTime.Now.Hour - (HourCount - 1 - i) + 24) % 24;
                var label = new TextBlock
                {
                    Text = $"{currentHour:D2}h",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)),
                    FontSize = 10
                };
                SetLeft(label, x);
                SetTop(label, chartHeight + 5);
                Children.Add(label);
            }
        }
    }

    private static System.Windows.Media.Brush GetBarColor(int value, int maxValue)
    {
        if (value == 0)
            return new SolidColorBrush(Color.FromRgb(0x2A, 0x34, 0x48)); // Dark gray for empty

        // Calculate intensity (darker to brighter blue)
        var intensity = (double)value / maxValue;
        var baseColor = Color.FromRgb(0x4A, 0x9E, 0xFF); // Blue
        
        var r = (byte)(baseColor.R * intensity);
        var g = (byte)(baseColor.G * intensity);
        var b = (byte)(baseColor.B * intensity);

        return new SolidColorBrush(Color.FromRgb(r, g, b));
    }
}

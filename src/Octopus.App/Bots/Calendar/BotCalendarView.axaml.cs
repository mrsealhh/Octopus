using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Octopus.App.Bots.Calendar;

public partial class BotCalendarView : UserControl
{
    public BotCalendarView()
    {
        InitializeComponent();
    }
}

internal static class BotCalendarBrushes
{
    private static readonly IBrush TodayAccentBrush = new SolidColorBrush(Color.Parse("#335b5bd6"));

    public static readonly IValueConverter TodayBadgeConverter =
        new FuncValueConverter<bool, IBrush>(isToday => isToday ? TodayAccentBrush : Brushes.Transparent);

    public static readonly IValueConverter MonthOpacityConverter =
        new FuncValueConverter<bool, double>(isCurrentMonth => isCurrentMonth ? 1.0 : 0.45);
}

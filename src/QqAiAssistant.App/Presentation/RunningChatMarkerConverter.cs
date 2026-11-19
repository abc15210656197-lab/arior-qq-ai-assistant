using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace QqAiAssistant.App.Presentation;

public sealed class RunningChatMarkerConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string sessionId, IReadOnlySet<string> running] && running.Contains(sessionId)
            ? Visibility.Visible : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

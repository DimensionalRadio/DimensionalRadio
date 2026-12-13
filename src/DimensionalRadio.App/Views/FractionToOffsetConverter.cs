using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 把 0-1 的进度换成左边距，给进度头那颗光点定位。
/// 绑两个值：进度比例和轨道实际宽度；减去半个点宽，别让点压在轨道尽头上探出去。
/// </summary>
internal sealed class FractionToOffsetConverter : IMultiValueConverter
{
    private const double DotRadius = 2.5;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var fraction = values.Length > 0 && values[0] is double number ? number : 0.0;
        var width = values.Length > 1 && values[1] is double actual ? actual : 0.0;

        var offset = Math.Clamp(fraction, 0.0, 1.0) * width - DotRadius;
        return new Thickness(Math.Max(0, offset), 0, 0, 0);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

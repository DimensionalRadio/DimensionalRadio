using System.Windows;
using System.Windows.Controls;

namespace DimensionalRadio.App.Views;

public partial class ShowView : UserControl
{
    public ShowView()
    {
        InitializeComponent();
    }

    private void OnPreviewFrameSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && e.NewSize.Width > 0)
            PreviewFrame.Height = e.NewSize.Width * 9 / 16;
    }
}

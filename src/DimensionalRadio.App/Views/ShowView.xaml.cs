using System.Windows;
using System.Windows.Controls;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Show;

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

    private void OnPickVinylColor(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShowViewModel vm) return;
        if (Window.GetWindow(this) is not { } owner) return;

        var picker = new ColorPickerWindow(vm.VinylColor) { Owner = owner };
        if (picker.ShowDialog() != true) return;
        vm.SetVinylColorCommand.Execute(ShowVinylColors.Normalize(picker.SelectedHex));
    }
}

using RK84Lighting.App.ViewModels;

namespace RK84Lighting.App.Views;

public partial class PerKeyView : System.Windows.Controls.UserControl
{
    public PerKeyView() => InitializeComponent();

    private void KeyboardCanvas_KeyInteracted(KeyCapViewModel key)
    {
        if (DataContext is MainViewModel vm)
            vm.InteractWithKey(key);
    }
}

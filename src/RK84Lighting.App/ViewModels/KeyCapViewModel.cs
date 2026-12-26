using CommunityToolkit.Mvvm.ComponentModel;
using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;

namespace RK84Lighting.App.ViewModels;

public sealed partial class KeyCapViewModel : ObservableObject
{
    public Rk84KeyDefinition Definition { get; }

    public int BufferIndex => Definition.BufferIndex;
    public string Label => Definition.Label;
    public int Row => Definition.Row;
    public double X => Definition.X;
    public double Width => Definition.Width;
    public string Zone => Definition.Zone;

    [ObservableProperty]
    private RgbColor _color;

    public string HexColor => Color.ToHex();
    public bool IsLit => Color.R > 0 || Color.G > 0 || Color.B > 0;

    public KeyCapViewModel(Rk84KeyDefinition definition, RgbColor initialColor)
    {
        Definition = definition;
        _color = initialColor;
    }

    partial void OnColorChanged(RgbColor value)
    {
        OnPropertyChanged(nameof(HexColor));
        OnPropertyChanged(nameof(IsLit));
    }
}

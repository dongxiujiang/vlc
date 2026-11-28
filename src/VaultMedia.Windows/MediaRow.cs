using System.ComponentModel;
using System.Windows.Media;
using VaultMedia.Library;
namespace VaultMedia.Windows;

public sealed class MediaRow(MediaSource source) : INotifyPropertyChanged
{
    private ImageSource? _image; private string _detail = $"{source.Size / 1048576.0:F1} MiB · 未解析";
    public MediaSource Source { get; } = source;
    public string Name => Source.DisplayName;
    public ImageSource? Image { get => _image; set { _image = value; PropertyChanged?.Invoke(this, new(nameof(Image))); } }
    public string Detail { get => _detail; set { _detail = value; PropertyChanged?.Invoke(this, new(nameof(Detail))); } }
    public int LoadingGeneration { get; set; } = -1;
    public event PropertyChangedEventHandler? PropertyChanged;
}

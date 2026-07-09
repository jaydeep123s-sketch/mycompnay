using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OverlayApp.Models;

public enum MessageRole { User, Assistant }

public class ChatMessage : INotifyPropertyChanged
{
    public MessageRole Role { get; set; }

    private string _text = string.Empty;
    public string Text
    {
        get => _text;
        set { _text = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

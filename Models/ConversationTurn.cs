using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace QuickTranslate.Models;

public sealed class ConversationTurn : INotifyPropertyChanged
{
    public ConversationTurn(string question) => Question = question;

    public string Question { get; }
    public ImageSource? ScreenshotPreview { get; init; }
    public Visibility ScreenshotVisibility => ScreenshotPreview is null ? Visibility.Collapsed : Visibility.Visible;
    internal byte[]? ScreenshotPng { get; set; }
    public string Answer { get; private set; } = string.Empty;
    public string Error { get; private set; } = string.Empty;
    public bool IsPending { get; private set; } = true;
    public Visibility LoadingVisibility =>
        IsPending && string.IsNullOrEmpty(Answer) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorVisibility => string.IsNullOrEmpty(Error) ? Visibility.Collapsed : Visibility.Visible;

    public event PropertyChangedEventHandler? PropertyChanged;

    // Failed streams can retain a partial answer on screen. Only send successful earlier turns.
    internal static IEnumerable<ConversationTurn> CompletedBefore(
        IEnumerable<ConversationTurn> conversation, ConversationTurn current) =>
        conversation.TakeWhile(turn => turn != current)
            .Where(turn => !turn.IsPending && turn.Error.Length == 0 && !string.IsNullOrWhiteSpace(turn.Answer));

    public void Start()
    {
        Answer = string.Empty;
        IsPending = true;
        Error = string.Empty;
        NotifyStateChanged();
    }

    public void Complete(string answer)
    {
        Answer = answer;
        IsPending = false;
        Error = string.Empty;
        NotifyStateChanged();
    }

    public void UpdateAnswer(string answer)
    {
        var wasEmpty = string.IsNullOrEmpty(Answer);
        Answer = answer;
        OnPropertyChanged(nameof(Answer));
        if (wasEmpty != string.IsNullOrEmpty(answer))
        {
            OnPropertyChanged(nameof(LoadingVisibility));
        }
    }

    public void Fail(string error)
    {
        IsPending = false;
        Error = error;
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        // Notify IsPending before Answer so streaming viewers switch to final render directly.
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(Answer));
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(ErrorVisibility));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

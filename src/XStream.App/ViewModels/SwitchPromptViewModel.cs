using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace XStream.App.ViewModels;

/// <summary>
/// "End this stream and play …?": asked when you press Play on another game while a stream is running (browsing Vexel
/// from the mini player), as a console asks before closing one game for another. B or "Keep playing" says no.
/// </summary>
public sealed partial class SwitchPromptViewModel : ObservableObject
{
    private TaskCompletionSource<bool>? _answer;

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Text { get; set; } = "";

    /// <summary>Asks; true when you choose to end the stream and play <paramref name="next"/>.</summary>
    public Task<bool> AskAsync(string next, string current)
    {
        _answer?.TrySetResult(false);
        _answer = new TaskCompletionSource<bool>();
        Title = $"Play {next}?";
        Text = $"This ends your stream of {current}. Anything not saved in the game may be lost.";
        IsOpen = true;
        return _answer.Task;
    }

    public void Answer(bool yes)
    {
        IsOpen = false;
        _answer?.TrySetResult(yes);
        _answer = null;
    }

    [RelayCommand] private void Confirm() => Answer(true);
    [RelayCommand] private void Cancel() => Answer(false);
}

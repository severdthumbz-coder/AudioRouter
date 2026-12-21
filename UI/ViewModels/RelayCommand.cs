using System.Windows.Input;

namespace AudioRouter.UI.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute; _canExecute = canExecute;
    }

    public RelayCommand(Action execute) : this(_ => execute()) { }

    /// <summary>Where command errors go (status bar, plus a tray balloon while hidden). Unset = a message box.</summary>
    public static Action<string>? ErrorSink { get; set; }

    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter)
    {
        try { _execute(parameter); }
        catch (Exception ex)
        {
            if (ErrorSink != null) ErrorSink(ex.Message);
            else System.Windows.MessageBox.Show(ex.Message, "AudioRouter", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }
}

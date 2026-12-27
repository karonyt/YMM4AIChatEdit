using System.Windows.Input;

namespace YMM4AIChatEdit.UI;

public sealed class Command(Action<object?> run, Func<bool>? can = null) : ICommand
{
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
    public bool CanExecute(object? parameter) => can?.Invoke() ?? true;
    public void Execute(object? parameter) => run(parameter);
}

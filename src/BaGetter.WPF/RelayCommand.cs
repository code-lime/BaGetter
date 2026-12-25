using System.Windows.Input;

namespace BaGetter.WPF;

public class RelayCommand(
    Action<object?> execute)
    : ICommand
{

    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter)
        => true;
    public void Execute(object? parameter)
        => execute(parameter);
}

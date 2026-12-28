using System.Windows.Input;

namespace Ami.Desktop;

internal sealed class MenuCommand(Action action) : ICommand {
    public event EventHandler? CanExecuteChanged {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => action();
}

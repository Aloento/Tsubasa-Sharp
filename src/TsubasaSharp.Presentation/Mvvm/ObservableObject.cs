using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TsubasaSharp.Presentation;

/// <summary>Minimal INotifyPropertyChanged base for the view models.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        RaisePropertyChanged(propertyName);
        return true;
    }

    /// <summary>
    /// Signals that every public property may have changed (language switch or bulk state change).
    /// INotifyPropertyChanged defines an empty property name as "all properties"; no reflection is needed,
    /// which keeps the view models trim/AOT friendly.
    /// </summary>
    public void RaiseAllPropertiesChanged() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

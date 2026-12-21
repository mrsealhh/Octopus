using System.ComponentModel;

namespace Octopus.Poc;

/// <summary>
/// Minimal INotifyPropertyChanged view model verifying NativeAOT-safe ObservableStateAdapter.For bridging.
/// </summary>
public sealed class PocStatusViewModel : INotifyPropertyChanged
{
    private string _statusText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                return;
            }

            _statusText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }
}

namespace Octopus.App.Common.Abstractions;

/// <summary>UI-framework-agnostic periodic timer that fires its callback on the UI dispatcher.</summary>
public interface IUiTimer : IDisposable
{
    TimeSpan Interval { get; set; }
    bool IsEnabled { get; }
    void Start();
    void Stop();
}

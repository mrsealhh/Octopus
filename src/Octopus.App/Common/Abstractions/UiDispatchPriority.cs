namespace Octopus.App.Common.Abstractions;

/// <summary>UI-framework-agnostic dispatch priority levels for scheduling work on the UI thread.</summary>
public enum UiDispatchPriority
{
    Background = 0,
    Normal = 1,
    Loaded = 2,
    Input = 3,
    Render = 4,
    Send = 5,
}

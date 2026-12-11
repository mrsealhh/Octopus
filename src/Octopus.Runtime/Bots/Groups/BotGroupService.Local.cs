using Octopus.Runtime;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupService
{
    private static Task<T> OnLocalUiAsync<T>(Func<Task<T>> action) => HostDispatcher.InvokeAsync(action);
}

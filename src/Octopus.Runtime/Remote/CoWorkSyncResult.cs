namespace Octopus.App.Remote;

/// <summary>
/// Successful outcome of <see cref="CoWorkIntegrationService.SyncProvidersAsync"/>; carries the number of live
/// models discovered from the CoWork gateway.
/// </summary>
public sealed record class ProviderSyncOk(int ModelCount);

/// <summary>
/// Failed outcome of <see cref="CoWorkIntegrationService.SyncProvidersAsync"/>; carries the error code returned
/// by the gateway or relay (e.g. <c>cowork_not_bound</c>, <c>cowork_reauth_required</c>).
/// </summary>
public sealed record class ProviderSyncFailed(string Error);

/// <summary>
/// Discriminated result of a CoWork provider synchronisation attempt. Exhaustive switch/match is enforced by
/// the compiler because all case types are enumerated here.
/// </summary>
public union ProviderSyncResult(ProviderSyncOk, ProviderSyncFailed);

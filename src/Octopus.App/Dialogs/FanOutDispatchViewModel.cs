using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Collab;
using Octopus.App.Localization;
using TKCode.Arc;

namespace Octopus.App.Dialogs;

/// <summary>An available GUI-capable agent offered in the Fan-out Dispatch dialog.</summary>
public sealed record FanOutAgentOption(string AgentId, string DisplayName);

/// <summary>An account choice offered for a candidate seat.</summary>
public sealed record FanOutAccountOption(string AccountId, string DisplayName);

/// <summary>One editable candidate seat row (2–4 per fan-out dispatch).</summary>
public sealed partial class FanOutSeatRowViewModel : ObservableObject
{
    private readonly Func<string, IReadOnlyList<FanOutAccountOption>>? _accountsForAgent;
    private readonly Action _onChanged;
    private readonly Action<FanOutSeatRowViewModel> _onRemove;

    public FanOutSeatRowViewModel(
        int seatNumber,
        IReadOnlyList<SelectOption> agentOptions,
        IReadOnlyList<SelectOption> effortOptions,
        string initialAgentId,
        Func<string, IReadOnlyList<FanOutAccountOption>>? accountsForAgent,
        Action onChanged,
        Action<FanOutSeatRowViewModel> onRemove)
    {
        SeatNumber = seatNumber;
        AgentOptions = agentOptions;
        EffortOptions = effortOptions;
        _accountsForAgent = accountsForAgent;
        _onChanged = onChanged;
        _onRemove = onRemove;
        SelectedAgentId = initialAgentId;
        SelectedEffort = "";
        SelectedAccountId = "";
        RefreshAccountsForSelectedAgent();
    }

    public IReadOnlyList<SelectOption> AgentOptions { get; }
    public IReadOnlyList<SelectOption> EffortOptions { get; }
    public ObservableCollection<SelectOption> AccountOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeatBadge))]
    public partial int SeatNumber { get; set; }

    public string SeatBadge => $"#{SeatNumber}";

    [ObservableProperty] public partial object? SelectedAgentId { get; set; }
    [ObservableProperty] public partial string ModelId { get; set; } = "";
    [ObservableProperty] public partial object? SelectedEffort { get; set; }
    [ObservableProperty] public partial object? SelectedAccountId { get; set; }
    [ObservableProperty] public partial bool CanRemove { get; set; }
    [ObservableProperty] public partial bool HasAccounts { get; set; }

    public string AgentIdValue => SelectedAgentId as string ?? "";
    public string? EffortValue => SelectedEffort is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
    public string? AccountIdValue => SelectedAccountId is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    partial void OnSelectedAgentIdChanged(object? value)
    {
        RefreshAccountsForSelectedAgent();
        _onChanged();
    }

    partial void OnModelIdChanged(string value) => _onChanged();
    partial void OnSelectedEffortChanged(object? value) => _onChanged();
    partial void OnSelectedAccountIdChanged(object? value) => _onChanged();

    private void RefreshAccountsForSelectedAgent()
    {
        AccountOptions.Clear();
        AccountOptions.Add(new SelectOption("", AppLangResources.Get(AppLangResourceKind.CollabFanOutSeatAccountDefault)));
        var agentId = AgentIdValue;
        var accounts = !string.IsNullOrWhiteSpace(agentId) && _accountsForAgent is not null
            ? _accountsForAgent(agentId)
            : [];
        foreach (var account in accounts)
        {
            AccountOptions.Add(new SelectOption(account.AccountId, account.DisplayName));
        }
        HasAccounts = accounts.Count > 0;
        var current = SelectedAccountId as string ?? "";
        if (!AccountOptions.Any(o => string.Equals(o.Value as string, current, StringComparison.Ordinal)))
        {
            SelectedAccountId = "";
        }
    }

    [RelayCommand]
    private void Remove() => _onRemove(this);

    public HumanFanOutSeat ToSeat() => new(
        AgentId: AgentIdValue,
        ModelId: string.IsNullOrWhiteSpace(ModelId) ? null : ModelId.Trim(),
        Effort: EffortValue,
        AccountId: AccountIdValue);
}

/// <summary>View model for the human-initiated multi-agent Fan-out Dispatch modal.</summary>
public sealed partial class FanOutDispatchViewModel : ObservableObject
{
    private readonly IReadOnlyList<SelectOption> _agentOptions;
    private readonly IReadOnlyList<SelectOption> _effortOptions;
    private readonly Func<string, IReadOnlyList<FanOutAccountOption>>? _accountsForAgent;

    public FanOutDispatchViewModel(
        IReadOnlyList<FanOutAgentOption> availableAgents,
        Func<string, IReadOnlyList<FanOutAccountOption>>? accountsForAgent = null,
        string? initialPrompt = null,
        HumanFanOutRequest? previous = null,
        string? error = null)
    {
        _accountsForAgent = accountsForAgent;
        _agentOptions = availableAgents
            .Select(a => new SelectOption(a.AgentId, a.DisplayName))
            .ToArray();
        _effortOptions =
        [
            new SelectOption("", AppLangResources.Get(AppLangResourceKind.CollabFanOutSeatEffortDefault)),
            new SelectOption("low", "Low"),
            new SelectOption("medium", "Medium"),
            new SelectOption("high", "High"),
            new SelectOption("max", "Max"),
        ];

        Prompt = previous?.Prompt ?? initialPrompt ?? "";
        BatchTitle = previous?.Title ?? "";
        IncludeUncommittedChanges = previous?.IncludeUncommittedChanges ?? false;
        Error = error ?? (_agentOptions.Count == 0
            ? AppLangResources.Get(AppLangResourceKind.CollabFanOutNoGuiAgents)
            : null);

        if (previous is { Seats.Count: >= CollabFanOut.MinSeats })
        {
            foreach (var seat in previous.Seats.Take(CollabFanOut.MaxSeats))
            {
                var agentId = _agentOptions.Any(o => string.Equals(o.Value as string, seat.AgentId, StringComparison.Ordinal))
                    ? seat.AgentId
                    : (_agentOptions.FirstOrDefault()?.Value as string ?? "");
                var row = CreateSeatRow(Seats.Count + 1, agentId);
                row.ModelId = seat.ModelId ?? "";
                row.SelectedEffort = seat.Effort ?? "";
                row.SelectedAccountId = seat.AccountId ?? "";
                Seats.Add(row);
            }
        }
        else if (_agentOptions.Count > 0)
        {
            var first = _agentOptions[0].Value as string ?? "";
            var second = _agentOptions.Count > 1 ? (_agentOptions[1].Value as string ?? first) : first;
            Seats.Add(CreateSeatRow(1, first));
            Seats.Add(CreateSeatRow(2, second));
        }

        SyncSeatControls();
    }

    public event EventHandler? ValidationChanged;

    public ObservableCollection<FanOutSeatRowViewModel> Seats { get; } = [];

    [ObservableProperty] public partial string Prompt { get; set; } = "";
    [ObservableProperty] public partial string BatchTitle { get; set; } = "";
    [ObservableProperty] public partial bool IncludeUncommittedChanges { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial bool IsSubmitting { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasAvailableAgents => _agentOptions.Count > 0;
    public bool CanAddSeat => !IsSubmitting && HasAvailableAgents && Seats.Count < CollabFanOut.MaxSeats;
    public bool CanConfirm =>
        !IsSubmitting
        && HasAvailableAgents
        && !string.IsNullOrWhiteSpace(Prompt)
        && Seats.Count is >= CollabFanOut.MinSeats and <= CollabFanOut.MaxSeats
        && Seats.All(s => !string.IsNullOrWhiteSpace(s.AgentIdValue));

    partial void OnPromptChanged(string value) => NotifyValidation();
    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnIsSubmittingChanged(bool value) => NotifyValidation();

    [RelayCommand]
    public void AddSeat()
    {
        if (!CanAddSeat) return;
        var nextAgent = _agentOptions[Seats.Count % _agentOptions.Count].Value as string ?? "";
        Seats.Add(CreateSeatRow(Seats.Count + 1, nextAgent));
        SyncSeatControls();
        NotifyValidation();
    }

    public void RemoveSeat(FanOutSeatRowViewModel row)
    {
        if (Seats.Count <= CollabFanOut.MinSeats) return;
        if (!Seats.Remove(row)) return;
        SyncSeatControls();
        NotifyValidation();
    }

    public HumanFanOutRequest BuildRequest() => new(
        Prompt: Prompt.Trim(),
        Seats: Seats.Select(s => s.ToSeat()).ToArray(),
        IncludeUncommittedChanges: IncludeUncommittedChanges,
        Title: string.IsNullOrWhiteSpace(BatchTitle) ? null : BatchTitle.Trim());

    private FanOutSeatRowViewModel CreateSeatRow(int number, string agentId) =>
        new(number, _agentOptions, _effortOptions, agentId, _accountsForAgent, NotifyValidation, RemoveSeat);

    private void SyncSeatControls()
    {
        var canRemove = Seats.Count > CollabFanOut.MinSeats;
        for (var i = 0; i < Seats.Count; i++)
        {
            Seats[i].SeatNumber = i + 1;
            Seats[i].CanRemove = canRemove;
        }
        OnPropertyChanged(nameof(CanAddSeat));
    }

    private void NotifyValidation()
    {
        OnPropertyChanged(nameof(CanAddSeat));
        OnPropertyChanged(nameof(CanConfirm));
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }
}

using VoiceReady.Core.Configuration;
using VoiceReady.Core.Detection;
using VoiceReady.Core.Input;

namespace VoiceReady.Core.Commands;

public sealed class CommandPlanExecutor
{
    private const string ClosedStateName = "GameplayNoMenu";
    private const string InteractionPromptStateName = "InteractionPrompt";
    private const string DoorCommandMenuStateName = "DoorCommandMenu";
    private const string TrappedDoorCommandMenuStateName = "TrappedDoorCommandMenu";
    private const string LockedDoorCommandMenuStateName = "LockedDoorCommandMenu";
    private const string LockedTrappedDoorCommandMenuStateName = "LockedTrappedDoorCommandMenu";

    private const string DoorwayCommandMenuStateName = "DoorwayCommandMenu";

    /// <summary>A door destroyed by explosives: the doorway layout plus a grayed Open Door slot.</summary>
    private const string DestroyedDoorCommandMenuStateName = "DestroyedDoorCommandMenu";

    /// <summary>Two-door chooser: 1 = "Doorway..." (nearer), 2 = "Other doorway..." (further away).</summary>
    private const string ThroughOpeningCommandMenuStateName = "ThroughOpeningCommandMenu";

    /// <summary>The doorway menu reached from the chooser (an alias of the shared breach-like submenu value).</summary>
    private const string ThroughOpeningDoorwaySubmenuStateName = "ThroughOpeningDoorwaySubmenu";

    /// <summary>Menu shown instead of the context menu while the selected team has queued (held) orders.</summary>
    private const string QueuedOrderMenuStateName = "QueuedOrderMenu";

    private const string ExecuteQueuedOptionKey = "1";
    private const string CancelQueuedOptionKey = "2";

    // How long after a queued command to watch for the game reopening the Execute/Cancel menu.
    private const int QueuedOrderMenuReopenWindowMilliseconds = 400;

    /// <summary>Door-menu variants that accept every plan written against <see cref="DoorCommandMenuStateName"/>.</summary>
    private static readonly string[] DoorMenuVariantStateNames =
    [
        TrappedDoorCommandMenuStateName,
        LockedDoorCommandMenuStateName,
        LockedTrappedDoorCommandMenuStateName
    ];

    private readonly MenuStateReader _menuStateReader;
    private readonly MenuStateReader _teamSelectionReader;
    private readonly IReadOnlyDictionary<string, int> _stateValuesByName;
    private readonly IReadOnlyDictionary<string, int> _teamValuesByName;
    private readonly KeyboardInput _keyboardInput;
    private readonly InputSettings _settings;
    private readonly int? _queuedOrderMenuValue;
    private readonly int? _doorValue;
    private readonly int? _doorwayValue;
    private readonly int? _destroyedDoorValue;
    private readonly int? _throughOpeningValue;
    private readonly int? _doorwaySubmenuValue;
    private readonly HashSet<int> _doorFamilyValues;

    public CommandPlanExecutor(
        MenuStateReader menuStateReader,
        IEnumerable<KnownMenuState> knownStates,
        MenuStateReader teamSelectionReader,
        IEnumerable<KnownTeamSelection> knownTeamSelections,
        KeyboardInput keyboardInput,
        InputSettings settings)
    {
        _menuStateReader = menuStateReader;
        _teamSelectionReader = teamSelectionReader;
        _keyboardInput = keyboardInput;
        _settings = settings;
        _stateValuesByName = knownStates
            .SelectMany(state => new[] { state.Name }.Concat(state.Aliases).Select(name => new KeyValuePair<string, int>(name, state.Value)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        _teamValuesByName = knownTeamSelections
            .SelectMany(selection => new[] { selection.Name }.Concat(selection.Aliases)
                .Select(name => new KeyValuePair<string, int>(name, selection.Value)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        _queuedOrderMenuValue = StateValue(QueuedOrderMenuStateName);
        _doorValue = StateValue(DoorCommandMenuStateName);
        _doorwayValue = StateValue(DoorwayCommandMenuStateName);
        _destroyedDoorValue = StateValue(DestroyedDoorCommandMenuStateName);
        _throughOpeningValue = StateValue(ThroughOpeningCommandMenuStateName);
        _doorwaySubmenuValue = StateValue(ThroughOpeningDoorwaySubmenuStateName);
        _doorFamilyValues = new[] { DoorCommandMenuStateName }.Concat(DoorMenuVariantStateNames)
            .Select(StateValue)
            .OfType<int>()
            .ToHashSet();
    }

    public bool TryExecute(CommandPlan plan, out string message)
    {
        using var shiftRelease = _keyboardInput.ReleaseShiftIfPressed();
        return TryExecuteCore(plan, out message);
    }

    private bool TryExecuteCore(CommandPlan plan, out string message)
    {
        if (plan.ExecutesQueued)
        {
            return TryExecuteQueuedCommands(plan, out message);
        }

        if (plan.CancelsQueued)
        {
            return TryCancelQueuedCommands(plan, out message);
        }

        if (plan.Steps.Count == 0 && !string.IsNullOrWhiteSpace(plan.TeamSelection))
        {
            return TrySelectTeamOnly(plan.TeamSelection, out message);
        }

        if (!_stateValuesByName.TryGetValue(plan.RequiredInitialState, out var requiredStateValue))
        {
            message = $"Unknown required state: {plan.RequiredInitialState}.";
            return false;
        }

        var allowedInitialStates = new List<(string Name, int Value)> { (plan.RequiredInitialState, requiredStateValue) };

        if (plan.Queued && !_settings.QueueModifier.IsBound)
        {
            message = "Queued commands need the Hold command key. Bind it in the Keybinds menu.";
            return false;
        }

        foreach (var stateName in plan.AlternativeInitialStates ?? [])
        {
            if (_stateValuesByName.TryGetValue(stateName, out var value))
            {
                allowedInitialStates.Add((stateName, value));
            }
        }
        foreach (var variant in plan.StateVariants ?? [])
        {
            if (_stateValuesByName.TryGetValue(variant.InitialState, out var value) &&
                allowedInitialStates.All(state => state.Value != value))
            {
                allowedInitialStates.Add((variant.InitialState, value));
            }
        }

        // Trapped and locked door menus accept everything written for the plain door menu, whether the door
        // menu is the plan's main state or only one of its variants.
        if (allowedInitialStates.Any(state => state.Name.Equals(DoorCommandMenuStateName, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var variantName in DoorMenuVariantStateNames)
            {
                if (_stateValuesByName.TryGetValue(variantName, out var variantValue) &&
                    allowedInitialStates.All(state => state.Value != variantValue))
                {
                    allowedInitialStates.Add((variantName, variantValue));
                }
            }
        }

        // A destroyed door has the doorway layout, so it accepts everything written for doorways.
        if (_destroyedDoorValue.HasValue &&
            allowedInitialStates.Any(state => state.Name.Equals(DoorwayCommandMenuStateName, StringComparison.OrdinalIgnoreCase)) &&
            allowedInitialStates.All(state => state.Value != _destroyedDoorValue.Value))
        {
            allowedInitialStates.Add((DestroyedDoorCommandMenuStateName, _destroyedDoorValue.Value));
        }

        var snapshot = _menuStateReader.Read();
        if (!snapshot.IsReliable)
        {
            message = "Menu state is not reliable enough to execute.";
            return false;
        }

        var isInteractionOverlayFallback = false;

        var allowedValues = allowedInitialStates.Select(state => state.Value).ToArray();

        // With two doors in the crosshair the game first shows a chooser (1 = nearer, 2 = other doorway).
        // Plans that work on a door or doorway accept it and pick the door before running their steps.
        var acceptsDoorChooser = _throughOpeningValue.HasValue &&
            allowedValues.Any(value => IsDoorFamily(value) || value == _doorwayValue);
        var entryValues = acceptsDoorChooser ? allowedValues.Append(_throughOpeningValue!.Value).ToArray() : allowedValues;

        // While the selected team has queued (held) orders, opening the command menu shows the Execute/Cancel
        // menu instead of the context menu, so it is accepted here and handled after team selection.
        var openValues = _queuedOrderMenuValue.HasValue ? entryValues.Append(_queuedOrderMenuValue.Value).ToArray() : entryValues;
        var queuedMenuOpen = false;

        if (snapshot.VotedValue.HasValue && entryValues.Contains(snapshot.VotedValue.Value))
        {
            requiredStateValue = snapshot.VotedValue.Value;
        }
        else if (IsQueuedOrderMenu(snapshot))
        {
            queuedMenuOpen = true;
        }
        else if (IsClosed(snapshot) && plan.CanOpenMenuFromClosed)
        {
            TapCommandMenuOpen();
            if (!WaitForAnyState(openValues, out var matchedState))
            {
                CloseIfOpen();
                message = $"Opened command menu, but expected {string.Join(" or ", allowedInitialStates.Select(state => state.Name))} did not appear.";
                return false;
            }

            queuedMenuOpen = matchedState == _queuedOrderMenuValue;
            requiredStateValue = matchedState;
        }
        else if (IsInteractionPrompt(snapshot) && allowedValues.Any(IsDoorFamily) && plan.CanOpenMenuFromClosed)
        {
            TapCommandMenuOpen();
            if (WaitForAnyState(openValues, out var matchedState))
            {
                queuedMenuOpen = matchedState == _queuedOrderMenuValue;
                requiredStateValue = matchedState;
            }
            else
            {
                requiredStateValue = ResolveInteractionOverlayFallbackState(plan, requiredStateValue);
                isInteractionOverlayFallback = true;
            }
        }
        else if (!allowedInitialStates.Any(state => snapshot.VotedValue == state.Value))
        {
            message = $"Wrong menu state. Expected {string.Join(" or ", allowedInitialStates.Select(state => state.Name))}, current value {snapshot.VotedValue}.";
            return false;
        }
        else
        {
            requiredStateValue = snapshot.VotedValue!.Value;
        }

        var teamSelected = !string.IsNullOrWhiteSpace(plan.TeamSelection);
        if (teamSelected && !TrySelectTeam(plan.TeamSelection!, out var teamMessage))
        {
            CloseIfOpen();
            message = teamMessage;
            return false;
        }

        // Queued orders belong to a team, so the menu is checked again after switching teams: the new team may
        // have orders queued (cancel them first), or may have none (the Execute/Cancel menu goes away).
        var cancelledQueuedOrders = false;
        if (queuedMenuOpen || (teamSelected && !isInteractionOverlayFallback))
        {
            var current = _menuStateReader.Read();
            if (current.IsReliable && entryValues.Contains(current.VotedValue!.Value))
            {
                requiredStateValue = current.VotedValue.Value;
            }
            else if (IsQueuedOrderMenu(current))
            {
                if (!TryCancelQueuedOrders(entryValues, out requiredStateValue, out var cancelMessage))
                {
                    CloseIfOpen();
                    message = cancelMessage;
                    return false;
                }

                cancelledQueuedOrders = true;
            }
            else if (queuedMenuOpen)
            {
                CloseIfOpen();
                message = $"Left the queued-order menu, but expected {string.Join(" or ", allowedInitialStates.Select(state => state.Name))} did not appear.";
                return false;
            }
        }

        // Queued commands are issued with the game's Hold command key down for every command key press.
        // The hold is released before closing the menu on failure, so the close input is not modified.
        // It starts before the doorway chooser: a new Hold press inside the doorway submenu the chooser opens
        // sends the game back to the chooser (and the next key then queues on the wrong door).
        IDisposable? queueHold = null;
        var doorNote = string.Empty;
        try
        {
            void StartQueueHold()
            {
                if (plan.Queued && queueHold is null)
                {
                    queueHold = _keyboardInput.HoldInput(_settings.QueueModifier);
                    Thread.Sleep(_settings.KeyHoldMilliseconds);
                }
            }

            if (acceptsDoorChooser && requiredStateValue == _throughOpeningValue)
            {
                StartQueueHold();
                if (!TryChooseDoor(plan, allowedValues, out requiredStateValue, out var chooseMessage))
                {
                    ReleaseThenClose(ref queueHold);
                    message = chooseMessage;
                    return false;
                }

                doorNote = plan.OtherDoor ? " on the other doorway" : " on the nearer doorway";
            }
            else if (plan.OtherDoor && _throughOpeningValue.HasValue && snapshot.IsDirect)
            {
                CloseIfOpen();
                message = "Only one door is targeted, so there is no other doorway to choose. Look through the first doorway at the second door.";
                return false;
            }

            var steps = ResolveSteps(plan, requiredStateValue);
            var isTrappedDoorCommandMenu = IsState(requiredStateValue, TrappedDoorCommandMenuStateName) ||
                IsState(requiredStateValue, LockedTrappedDoorCommandMenuStateName);
            var isLockedDoorCommandMenu = IsState(requiredStateValue, LockedDoorCommandMenuStateName) ||
                IsState(requiredStateValue, LockedTrappedDoorCommandMenuStateName);

            // Locked doors are only distinguishable through reflection. With pointer-path fallback, or when an
            // interaction prompt hid the menu state, the lock is unknown, so keep the old behavior and press the key.
            // Checked for any plan that lands on a door menu (e.g. "move" uses Open/Move on key 2 too).
            var lockStateKnown = snapshot.IsDirect && !isInteractionOverlayFallback && IsDoorFamily(requiredStateValue);
            var lockBlock = steps.Select(step => GetLockBlockReason(step, isLockedDoorCommandMenu, lockStateKnown))
                .FirstOrDefault(reason => reason is not null);
            if (lockBlock is not null)
            {
                ReleaseThenClose(ref queueHold);
                message = cancelledQueuedOrders ? $"{lockBlock} The team's queued orders were already cancelled." : lockBlock;
                return false;
            }

            StartQueueHold();
            foreach (var step in steps)
            {
                if (step.Name.Equals("DisarmTrap", StringComparison.OrdinalIgnoreCase) && !isTrappedDoorCommandMenu)
                {
                    ReleaseThenClose(ref queueHold);
                    message = "Current door menu does not indicate an identified trap.";
                    return false;
                }

                TapNumberKey(ResolveTrapAwareKey(step, isTrappedDoorCommandMenu));
                Thread.Sleep(_settings.BetweenKeysMilliseconds);

                if (string.IsNullOrWhiteSpace(step.ExpectedStateAfter))
                {
                    continue;
                }

                if (!_stateValuesByName.TryGetValue(step.ExpectedStateAfter, out var expectedStateValue))
                {
                    ReleaseThenClose(ref queueHold);
                    message = $"Unknown expected state after {step.Name}: {step.ExpectedStateAfter}.";
                    return false;
                }

                // A queued command can be taken early: on a doorway reached through the two-door chooser, Stack Up
                // is queued straight away with the default formation and the game shows Execute/Cancel.
                var waitValues = plan.Queued && _queuedOrderMenuValue.HasValue
                    ? new[] { expectedStateValue, _queuedOrderMenuValue.Value }
                    : new[] { expectedStateValue };
                if (WaitForAnyState(waitValues, out var reachedState) && reachedState != expectedStateValue)
                {
                    ReleaseThenClose(ref queueHold);
                    var isLastStep = ReferenceEquals(step, steps[^1]);
                    message = $"Queued {plan.Name}{doorNote}{(isLastStep ? string.Empty : $" (the game queued {step.Name} with its default options)")}{CancelNote(cancelledQueuedOrders, plan.Queued)}.";
                    return true;
                }

                if (reachedState != expectedStateValue)
                {
                    if (step.CompletesIfMenuCloses && IsClosed(_menuStateReader.Read()))
                    {
                        queueHold?.Dispose();
                        queueHold = null;
                        if (plan.Queued)
                        {
                            CloseQueuedOrderMenuAfterQueueing();
                        }

                        message = $"{(plan.Queued ? "Queued" : "Executed")} {plan.Name}{doorNote} ({step.Name} ran directly){CancelNote(cancelledQueuedOrders, plan.Queued)}.";
                        return true;
                    }

                    if (!isInteractionOverlayFallback)
                    {
                        ReleaseThenClose(ref queueHold);
                        message = $"Step {step.Name} did not transition to {step.ExpectedStateAfter}.";
                        return false;
                    }
                }
            }
        }
        finally
        {
            queueHold?.Dispose();
        }

        if (plan.Queued)
        {
            CloseQueuedOrderMenuAfterQueueing();
        }

        message = $"{(plan.Queued ? "Queued" : "Executed")} {plan.Name}{doorNote}{CancelNote(cancelledQueuedOrders, plan.Queued)}.";
        return true;
    }

    private static string? GetLockBlockReason(CommandStep step, bool isLockedDoorCommandMenu, bool lockStateKnown)
    {
        if (!lockStateKnown)
        {
            return null;
        }

        // On a locked door key 2 is Pick Lock and runs immediately, so the root-menu Open step
        // would pick the lock instead of opening the clear submenu.
        if (isLockedDoorCommandMenu && step.Name.Equals("OpenOrMove", StringComparison.OrdinalIgnoreCase))
        {
            return "The door is locked. Say \"pick the lock\" or breach it.";
        }

        // On an unlocked door key 2 opens the Open submenu instead of picking a lock.
        if (!isLockedDoorCommandMenu && step.Name.Equals("PickLock", StringComparison.OrdinalIgnoreCase))
        {
            return "The door is not locked (or the lock has not been discovered yet).";
        }

        return null;
    }

    private void ReleaseThenClose(ref IDisposable? hold)
    {
        hold?.Dispose();
        hold = null;
        CloseIfOpen();
    }

    /// <summary>
    /// After some queued commands (stack up, fall in) the game reopens the command menu on Execute/Cancel.
    /// Waits briefly for that and closes it, so the player is not left in the menu.
    /// </summary>
    private void CloseQueuedOrderMenuAfterQueueing()
    {
        if (!_queuedOrderMenuValue.HasValue)
        {
            return;
        }

        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(QueuedOrderMenuReopenWindowMilliseconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (IsQueuedOrderMenu(_menuStateReader.Read()))
            {
                CloseIfOpen();
                return;
            }

            Thread.Sleep(25);
        }
    }

    // The game cannot add to a team's queued orders (opening the menu shows Execute/Cancel, even with the
    // Hold command key down), so a new queued command replaces them.
    private static string CancelNote(bool cancelledQueuedOrders, bool queued) =>
        !cancelledQueuedOrders ? string.Empty
        : queued ? " (replaced the team's queued orders)"
        : " (cancelled queued orders first)";

    /// <summary>
    /// Executes queued orders. The game's execute key (Z) is fastest and acts on the selected team, so it is
    /// used whenever no team switch is needed. Switching teams needs the command menu open anyway, so then
    /// the menu's own Execute option is picked instead.
    /// </summary>
    private bool TryExecuteQueuedCommands(CommandPlan plan, out string message)
    {
        var team = string.IsNullOrWhiteSpace(plan.TeamSelection) ? null : plan.TeamSelection;
        if (!_settings.ExecuteQueued.IsBound || (team is not null && !IsTeamSelected(team)))
        {
            return TryChooseQueuedOrderOption(team, ExecuteQueuedOptionKey, "Executed", out message);
        }

        var snapshot = _menuStateReader.Read();
        if (IsQueuedOrderMenu(snapshot))
        {
            TapNumberKey(ExecuteQueuedOptionKey);
            message = $"Executed queued orders{TeamSuffix(team)}.";
            return true;
        }

        // An interaction prompt (looking at a door) is not an open menu: "closing" it would open the menu.
        if (snapshot.IsReliable && !IsClosed(snapshot) && !IsInteractionPrompt(snapshot))
        {
            CloseIfOpen();
            Thread.Sleep(_settings.BetweenKeysMilliseconds);
        }

        _keyboardInput.TapInput(_settings.ExecuteQueued, TimeSpan.FromMilliseconds(_settings.KeyHoldMilliseconds));
        message = $"Executed queued orders{TeamSuffix(team)} ({_settings.ExecuteQueued.DisplayName}).";
        return true;
    }

    private bool TryCancelQueuedCommands(CommandPlan plan, out string message)
    {
        var team = string.IsNullOrWhiteSpace(plan.TeamSelection) ? null : plan.TeamSelection;
        return TryChooseQueuedOrderOption(team, CancelQueuedOptionKey, "Cancelled", out message);
    }

    /// <summary>Opens the command menu, selects <paramref name="team"/>, and picks an Execute/Cancel option.</summary>
    private bool TryChooseQueuedOrderOption(string? team, string optionKey, string verb, out string message)
    {
        var snapshot = _menuStateReader.Read();
        if (!snapshot.IsReliable)
        {
            message = "Menu state is not reliable enough to execute.";
            return false;
        }

        if (IsClosed(snapshot) || IsInteractionPrompt(snapshot))
        {
            TapCommandMenuOpen();
            if (!WaitUntil(state => !IsClosed(state) && !IsInteractionPrompt(state)))
            {
                // Still reads as closed or as the prompt: the menu may not be open, so pressing the menu key
                // again could open it rather than close it.
                message = "Could not open the command menu.";
                return false;
            }
        }

        if (team is not null && !TrySelectTeam(team, out var teamMessage))
        {
            CloseIfOpen();
            message = teamMessage;
            return false;
        }

        if (_queuedOrderMenuValue is null || !WaitForState(_queuedOrderMenuValue.Value))
        {
            var current = _menuStateReader.Read();
            CloseIfOpen();

            // Without reflection the Execute/Cancel menu cannot be recognized, so fall back to the execute key.
            if (!current.IsDirect && optionKey == ExecuteQueuedOptionKey && _settings.ExecuteQueued.IsBound)
            {
                Thread.Sleep(_settings.BetweenKeysMilliseconds);
                _keyboardInput.TapInput(_settings.ExecuteQueued, TimeSpan.FromMilliseconds(_settings.KeyHoldMilliseconds));
                message = $"Pressed {_settings.ExecuteQueued.DisplayName}{TeamSuffix(team)} (queued orders cannot be detected without reflection).";
                return true;
            }

            message = $"No queued orders{TeamSuffix(team)}.";
            return false;
        }

        TapNumberKey(optionKey);

        // The game may close the menu itself after the choice; closing before it settles could reopen it.
        WaitUntil(state => !IsQueuedOrderMenu(state));
        CloseIfOpen();
        message = $"{verb} queued orders{TeamSuffix(team)}.";
        return true;
    }

    /// <summary>
    /// Picks Cancel on the Execute/Cancel menu, then waits for one of <paramref name="allowedValues"/>.
    /// The game may close the menu after cancelling, in which case it is reopened.
    /// </summary>
    private bool TryCancelQueuedOrders(int[] allowedValues, out int stateValue, out string message)
    {
        TapNumberKey(CancelQueuedOptionKey);
        Thread.Sleep(_settings.BetweenKeysMilliseconds);

        var closedValue = _stateValuesByName.TryGetValue(ClosedStateName, out var closed) ? closed : (int?)null;
        var waitValues = closedValue.HasValue ? allowedValues.Append(closedValue.Value) : allowedValues;
        if (WaitForAnyState(waitValues, out stateValue) && stateValue != closedValue)
        {
            message = string.Empty;
            return true;
        }

        if (IsClosed(_menuStateReader.Read()))
        {
            TapCommandMenuOpen();
            if (WaitForAnyState(allowedValues, out stateValue))
            {
                message = string.Empty;
                return true;
            }
        }

        stateValue = 0;
        message = IsQueuedOrderMenu(_menuStateReader.Read())
            ? "Cancelled a queued order, but the team still has queued orders."
            : "Cancelled queued orders, but the expected command menu did not appear.";
        return false;
    }

    private bool IsTeamSelected(string team)
    {
        if (!_teamValuesByName.TryGetValue(team, out var expectedValue))
        {
            return false;
        }

        var snapshot = _teamSelectionReader.Read();
        return snapshot.IsReliable && snapshot.VotedValue == expectedValue;
    }

    private bool IsQueuedOrderMenu(MenuStateSnapshot snapshot) =>
        _queuedOrderMenuValue.HasValue && snapshot.IsReliable && snapshot.VotedValue == _queuedOrderMenuValue;

    private static string TeamSuffix(string? team) => team is null ? string.Empty : $" for {team} team";

    private IReadOnlyList<CommandStep> ResolveSteps(CommandPlan plan, int initialStateValue)
    {
        // Variants written for the plain door menu also cover the trapped and locked door menus, and
        // doorway variants cover destroyed doors.
        var lookupValue = IsDoorFamily(initialStateValue) && _doorValue.HasValue ? _doorValue.Value
            : initialStateValue == _destroyedDoorValue && _doorwayValue.HasValue ? _doorwayValue.Value
            : initialStateValue;
        foreach (var variant in plan.StateVariants ?? [])
        {
            if (_stateValuesByName.TryGetValue(variant.InitialState, out var variantValue) &&
                (variantValue == initialStateValue || variantValue == lookupValue))
            {
                return variant.Steps;
            }
        }

        return plan.Steps;
    }

    private bool IsDoorFamily(int stateValue) =>
        _doorFamilyValues.Contains(stateValue);

    /// <summary>
    /// Picks the nearer (1) or other (2) doorway on the two-door chooser and waits for its menu. A doorway
    /// reached this way opens as a submenu that shares its value with the breach submenu, so that value is
    /// read as the doorway menu here.
    /// </summary>
    private bool TryChooseDoor(CommandPlan plan, int[] allowedValues, out int stateValue, out string message)
    {
        var which = plan.OtherDoor ? "other" : "nearer";
        TapNumberKey(plan.OtherDoor ? "2" : "1");

        var targets = allowedValues.ToList();
        if (_doorwaySubmenuValue.HasValue)
        {
            targets.Add(_doorwaySubmenuValue.Value);
        }

        if (!WaitForAnyState(targets, out stateValue))
        {
            message = $"Chose the {which} doorway, but its menu ({DescribeState(_menuStateReader.Read())}) did not support {plan.Name}.";
            return false;
        }

        if (stateValue == _doorwaySubmenuValue && !allowedValues.Contains(stateValue))
        {
            if (_doorwayValue is null || !allowedValues.Contains(_doorwayValue.Value))
            {
                message = $"The {which} doorway is open, so {plan.Name} is not available there.";
                return false;
            }

            stateValue = _doorwayValue.Value;
        }

        message = string.Empty;
        return true;
    }

    private string ResolveTrapAwareKey(CommandStep step, bool isTrappedDoorCommandMenu)
    {
        if (!isTrappedDoorCommandMenu)
        {
            return step.Key;
        }

        return step.Name switch
        {
            "WedgeDoor" => "7",
            "RemoveWedge" => "7",
            "OpenOrCloseDoor" => "9",
            "DoorCover" => "8",
            _ => step.Key
        };
    }

    /// <summary>State name for messages, or the reader's detail (e.g. "unmapped page ...") when it has none.</summary>
    private string DescribeState(MenuStateSnapshot snapshot)
    {
        var name = snapshot.VotedValue.HasValue
            ? _stateValuesByName.FirstOrDefault(pair => pair.Value == snapshot.VotedValue.Value).Key
            : null;
        return name ?? snapshot.Detail ?? "unknown menu";
    }

    private int? StateValue(string stateName) =>
        _stateValuesByName.TryGetValue(stateName, out var value) ? value : null;

    private bool IsState(int stateValue, string stateName)
    {
        return _stateValuesByName.TryGetValue(stateName, out var expectedValue) && stateValue == expectedValue;
    }

    private bool TrySelectTeamOnly(string teamSelection, out string message)
    {
        var snapshot = _menuStateReader.Read();
        if (!snapshot.IsReliable || !IsClosed(snapshot))
        {
            message = "Team-only selection requires gameplay with no menu open.";
            return false;
        }

        TapCommandMenuOpen();
        if (!WaitForOpenMenu())
        {
            CloseIfOpen();
            message = "Could not open a command menu for team selection.";
            return false;
        }

        var selected = TrySelectTeam(teamSelection, out message);
        CloseIfOpen();
        return selected;
    }

    private bool TrySelectTeam(string teamSelection, out string message)
    {
        if (!_teamValuesByName.TryGetValue(teamSelection, out var expectedValue))
        {
            message = $"Unknown team selection: {teamSelection}.";
            return false;
        }

        var snapshot = _teamSelectionReader.Read();
        if (!snapshot.IsReliable)
        {
            message = "Team selection state is not reliable enough to execute.";
            return false;
        }

        if (snapshot.VotedValue == expectedValue)
        {
            message = $"{teamSelection} team is already selected.";
            return true;
        }

        var offeredTeams = new HashSet<int> { snapshot.VotedValue!.Value };
        for (var attempt = 0; attempt < _settings.TeamSelectionMaximumScrolls; attempt++)
        {
            _keyboardInput.ScrollWheel(_settings.TeamSelectionWheelDelta);

            if (WaitForTeamSelection(expectedValue))
            {
                message = $"Selected {teamSelection} team.";
                return true;
            }

            if (_teamSelectionReader.Read() is { IsReliable: true, VotedValue: { } seen })
            {
                offeredTeams.Add(seen);
            }
        }

        // The game skips a team that cannot take orders (e.g. its officers are down), so say which ones it offered.
        var offeredNames = _teamValuesByName.Where(pair => offeredTeams.Contains(pair.Value)).Select(pair => pair.Key);
        var offered = string.Join(", ", offeredNames);
        message = offered.Length == 0
            ? $"Could not select {teamSelection} team."
            : $"Could not select {teamSelection} team. The game only offered {offered}.";
        return false;
    }

    private bool IsClosed(MenuStateSnapshot snapshot)
    {
        return _stateValuesByName.TryGetValue(ClosedStateName, out var closedValue) && snapshot.VotedValue == closedValue;
    }

    private bool IsInteractionPrompt(MenuStateSnapshot snapshot)
    {
        return _stateValuesByName.TryGetValue(InteractionPromptStateName, out var interactionPromptValue) &&
            snapshot.VotedValue == interactionPromptValue;
    }

    private int ResolveInteractionOverlayFallbackState(CommandPlan plan, int defaultStateValue)
    {
        if (plan.Steps.Any(step => step.Name.Equals("DisarmTrap", StringComparison.OrdinalIgnoreCase)) &&
            _stateValuesByName.TryGetValue(TrappedDoorCommandMenuStateName, out var trappedDoorValue))
        {
            return trappedDoorValue;
        }

        if (plan.Steps.Any(step => step.Name.Equals("PickLock", StringComparison.OrdinalIgnoreCase)) &&
            _stateValuesByName.TryGetValue(LockedDoorCommandMenuStateName, out var lockedDoorValue))
        {
            return lockedDoorValue;
        }

        // An interaction prompt means the player is looking at a door; plans whose main state is elsewhere
        // (e.g. cover) run their door variant.
        if (!plan.RequiredInitialState.Equals(DoorCommandMenuStateName, StringComparison.OrdinalIgnoreCase) &&
            _doorValue.HasValue &&
            (plan.StateVariants ?? []).Any(variant => variant.InitialState.Equals(DoorCommandMenuStateName, StringComparison.OrdinalIgnoreCase)))
        {
            return _doorValue.Value;
        }

        return defaultStateValue;
    }

    private void TapCommandMenuOpen()
    {
        _keyboardInput.TapInput(_settings.CommandMenuOpen, TimeSpan.FromMilliseconds(_settings.KeyHoldMilliseconds));
    }

    private void CloseIfOpen()
    {
        var snapshot = _menuStateReader.Read();
        if (snapshot.IsReliable && !IsClosed(snapshot))
        {
            TapCommandMenuOpen();
        }
    }

    private bool WaitForState(int expectedValue)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(_settings.StateTransitionTimeoutMilliseconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snapshot = _menuStateReader.Read();
            if (snapshot.IsReliable && snapshot.VotedValue == expectedValue)
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return false;
    }

    private bool WaitForAnyState(IEnumerable<int> expectedValues, out int matchedState)
    {
        var expected = expectedValues.ToHashSet();
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(_settings.StateTransitionTimeoutMilliseconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snapshot = _menuStateReader.Read();
            if (snapshot.IsReliable && snapshot.VotedValue.HasValue && expected.Contains(snapshot.VotedValue.Value))
            {
                matchedState = snapshot.VotedValue.Value;
                return true;
            }

            Thread.Sleep(25);
        }

        matchedState = 0;
        return false;
    }

    private bool WaitUntil(Func<MenuStateSnapshot, bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(_settings.StateTransitionTimeoutMilliseconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snapshot = _menuStateReader.Read();
            if (snapshot.IsReliable && condition(snapshot))
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return false;
    }

    private bool WaitForOpenMenu()
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(_settings.StateTransitionTimeoutMilliseconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snapshot = _menuStateReader.Read();
            if (snapshot.IsReliable && !IsClosed(snapshot))
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return false;
    }

    private bool WaitForTeamSelection(int expectedValue)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(
            Math.Min(_settings.StateTransitionTimeoutMilliseconds, 250));
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snapshot = _teamSelectionReader.Read();
            if (snapshot.IsReliable && snapshot.VotedValue == expectedValue)
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return false;
    }

    private void TapNumberKey(string key)
    {
        _keyboardInput.TapInput(_settings.GetCommandKey(key), TimeSpan.FromMilliseconds(_settings.KeyHoldMilliseconds));
    }
}

namespace QqAiAssistant.Search.Authorization;

public sealed record ActiveQueryScope(Guid Generation, QueryScope Scope);

public sealed class ScopeChangeProposal
{
    internal ScopeChangeProposal(
        Guid proposalId,
        Guid? baseGeneration,
        QueryScope requestedScope,
        bool requiresExplicitConsent)
    {
        ProposalId = proposalId;
        BaseGeneration = baseGeneration;
        RequestedScope = requestedScope;
        RequiresExplicitConsent = requiresExplicitConsent;
    }

    public Guid ProposalId { get; }

    public Guid? BaseGeneration { get; }

    public QueryScope RequestedScope { get; }

    public bool RequiresExplicitConsent { get; }
}

public sealed class ScopeChangeConfirmation
{
    internal ScopeChangeConfirmation(
        Guid confirmationId,
        Guid proposalId,
        Guid? baseGeneration)
    {
        ConfirmationId = confirmationId;
        ProposalId = proposalId;
        BaseGeneration = baseGeneration;
    }

    public Guid ConfirmationId { get; }

    public Guid ProposalId { get; }

    public Guid? BaseGeneration { get; }
}

public sealed class ScopeConsentRequiredException : InvalidOperationException
{
    public ScopeConsentRequiredException() :
        base("This scope would expose new data and requires explicit consent.")
    {
    }
}

public sealed class StaleScopeException(string message) : InvalidOperationException(message);

public sealed class InvalidScopeProposalException(string message) :
    InvalidOperationException(message);

public sealed class ScopeConfirmationMismatchException(string message) :
    InvalidOperationException(message);

public sealed class ScopeProposalAlreadyConfirmedException() :
    InvalidOperationException("This scope proposal already has a confirmation.");

public sealed class NoActiveScopeException() :
    InvalidOperationException("No query scope is currently authorized.");

public sealed class ActiveQueryScopeManager
{
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, ScopeChangeProposal> _pendingProposals = [];
    private readonly Dictionary<Guid, ScopeChangeConfirmation> _confirmationsByProposal = [];
    private ActiveQueryScope? _active;

    public ActiveQueryScope? GetCurrent()
    {
        lock (_sync)
        {
            return _active;
        }
    }

    public ScopeChangeProposal Propose(QueryScope requestedScope)
    {
        ArgumentNullException.ThrowIfNull(requestedScope);
        lock (_sync)
        {
            var proposal = new ScopeChangeProposal(
                Guid.NewGuid(),
                _active?.Generation,
                requestedScope,
                requiresExplicitConsent: _active is null ||
                    !requestedScope.IsCoverageSubsetOf(_active.Scope));
            _pendingProposals.Add(proposal.ProposalId, proposal);
            return proposal;
        }
    }

    public ScopeChangeConfirmation Confirm(ScopeChangeProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        lock (_sync)
        {
            return ConfirmUnderLock(proposal);
        }
    }

    public ActiveQueryScope Apply(
        ScopeChangeProposal proposal,
        ScopeChangeConfirmation? confirmation)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        lock (_sync)
        {
            return ApplyUnderLock(proposal, confirmation);
        }
    }

    public ActiveQueryScope GetActive(Guid expectedGeneration)
    {
        lock (_sync)
        {
            if (_active is null)
            {
                throw new NoActiveScopeException();
            }
            if (_active.Generation != expectedGeneration)
            {
                throw new StaleScopeException(
                    "The requested scope generation is no longer active.");
            }

            return _active;
        }
    }

    public void Revoke()
    {
        lock (_sync)
        {
            _active = null;
            _pendingProposals.Clear();
            _confirmationsByProposal.Clear();
        }
    }

    private ScopeChangeConfirmation ConfirmUnderLock(ScopeChangeProposal proposal)
    {
        ValidatePendingProposalUnderLock(proposal);
        if (!RequiresConsentUnderLock(proposal))
        {
            throw new InvalidOperationException(
                "This proposal does not expose new data and needs no confirmation.");
        }
        if (_confirmationsByProposal.ContainsKey(proposal.ProposalId))
        {
            throw new ScopeProposalAlreadyConfirmedException();
        }

        var confirmation = new ScopeChangeConfirmation(
            Guid.NewGuid(),
            proposal.ProposalId,
            proposal.BaseGeneration);
        _confirmationsByProposal.Add(proposal.ProposalId, confirmation);
        return confirmation;
    }

    private ActiveQueryScope ApplyUnderLock(
        ScopeChangeProposal proposal,
        ScopeChangeConfirmation? confirmation)
    {
        ValidatePendingProposalUnderLock(proposal);
        var requiresConsent = RequiresConsentUnderLock(proposal);
        if (requiresConsent)
        {
            if (confirmation is null)
            {
                throw new ScopeConsentRequiredException();
            }
            ValidateConfirmationUnderLock(proposal, confirmation);
        }
        else if (confirmation is not null)
        {
            throw new ScopeConfirmationMismatchException(
                "A confirmation cannot be applied to a proposal that needs no consent.");
        }

        var coverageChanged = _active is null ||
            !proposal.RequestedScope.HasSameCoverage(_active.Scope);
        var result = coverageChanged
            ? new ActiveQueryScope(Guid.NewGuid(), proposal.RequestedScope)
            : _active!;

        _pendingProposals.Remove(proposal.ProposalId);
        _confirmationsByProposal.Remove(proposal.ProposalId);
        if (coverageChanged)
        {
            _active = result;
            // Every other outstanding proposal was based on the old generation.
            _pendingProposals.Clear();
            _confirmationsByProposal.Clear();
        }

        return result;
    }

    private void ValidatePendingProposalUnderLock(ScopeChangeProposal proposal)
    {
        if (proposal.BaseGeneration != _active?.Generation)
        {
            throw new StaleScopeException(
                "The active scope changed after this proposal was created.");
        }
        if (!_pendingProposals.TryGetValue(proposal.ProposalId, out var issued) ||
            !ReferenceEquals(issued, proposal))
        {
            throw new InvalidScopeProposalException(
                "The scope proposal is unknown or was already consumed.");
        }
    }

    private bool RequiresConsentUnderLock(ScopeChangeProposal proposal) =>
        _active is null || !proposal.RequestedScope.IsCoverageSubsetOf(_active.Scope);

    private void ValidateConfirmationUnderLock(
        ScopeChangeProposal proposal,
        ScopeChangeConfirmation confirmation)
    {
        if (confirmation.ProposalId != proposal.ProposalId ||
            confirmation.BaseGeneration != proposal.BaseGeneration ||
            !_confirmationsByProposal.TryGetValue(
                proposal.ProposalId,
                out var issued) ||
            !ReferenceEquals(issued, confirmation))
        {
            throw new ScopeConfirmationMismatchException(
                "The confirmation does not belong to this proposal and generation.");
        }
    }
}

using FluentValidation;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Sourcing;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.Application.Cycles;

/// <summary>DryRun is the only mode, so the command has no mode.</summary>
public sealed record StartCycleCommand(Guid JobPostingId);

public sealed class StartCycleValidator : AbstractValidator<StartCycleCommand>
{
    public StartCycleValidator() => RuleFor(x => x.JobPostingId).NotEmpty();
}

/// <summary>
/// Queues a DryRun cycle and returns at once (F0.4-BR1). Nothing runs here: the worker, a separate host with a browser,
/// takes the cycle from the queue.
/// </summary>
public sealed class StartCycleHandler(
    IJobPostingRepository postings,
    ICvRepository cvs,
    ICycleRepository cycles,
    IUnitOfWork unitOfWork,
    IValidator<StartCycleCommand> validator,
    TimeProvider timeProvider)
{
    public async Task<Result<CycleDto>> HandleAsync(StartCycleCommand command, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        if (await postings.GetApplyTargetAsync(command.JobPostingId, cancellationToken) is null)
        {
            return ApplyErrors.PostingNotFound;
        }

        if (await cvs.GetActiveAsync(cancellationToken) is null)
        {
            return ApplyErrors.NoProfile;
        }

        var cycle = Cycle.Queue(command.JobPostingId, timeProvider.GetUtcNow());
        cycles.Add(cycle);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return cycle.ToDto();
    }
}

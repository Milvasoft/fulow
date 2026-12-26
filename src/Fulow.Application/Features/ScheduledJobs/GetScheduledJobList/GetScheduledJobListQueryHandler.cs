using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Fulow.Application.Dtos.ScheduledJobDtos;
using Milvasoft.Components.CQRS.Query;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions;
using Milvasoft.Core.Helpers;
using Milvasoft.DataAccess.EfCore.Utils;
using System.Linq.Expressions;
using System.Text.Json;

namespace Fulow.Application.Features.ScheduledJobs.GetScheduledJobList;

/// <summary>
/// Handles the scheduledjob list operation.
/// </summary>
/// <param name="scheduledjobRepository"></param>
/// <param name="fulowDbContextAccessor"></param>
/// <param name="cache"></param>
/// <param name="projectContext"></param>
public class GetScheduledJobListQueryHandler(IFulowRepositoryBase<ScheduledJob> scheduledjobRepository, IFulowDbContextAccessor fulowDbContextAccessor, IMemoryCache cache, IProjectContext projectContext = null) : IInterceptable, IListQueryHandler<GetScheduledJobListQuery, ScheduledJobListDto>
{
    private readonly IFulowRepositoryBase<ScheduledJob> _scheduledjobRepository = scheduledjobRepository;
    private readonly IFulowDbContextAccessor _fulowDbContextAccessor = fulowDbContextAccessor;

    /// <inheritdoc/>
    public async Task<ListResponse<ScheduledJobListDto>> Handle(GetScheduledJobListQuery request, CancellationToken cancellationToken)
    {
        Expression<Func<ScheduledJob, bool>> predicate = null;

        // The conditions on several columns below are answered by a trigram index over exactly these columns.
        if (!string.IsNullOrWhiteSpace(request.SearchTerm))
        {

            if (Guid.TryParse(request.SearchTerm, out var guid))
            {
                predicate = c => c.Id == guid;
            }
            else
            {
                foreach (var word in request.SearchTerm.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                {
                    var pattern = word.ToContainsPattern();

                    predicate = And(predicate, c => EF.Functions.ILike(c.DisplayName, pattern, FulowExtensions.LikeEscapeCharacter) ||
                                                    EF.Functions.ILike(c.Description, pattern, FulowExtensions.LikeEscapeCharacter) ||
                                                    EF.Functions.ILike(c.Tags, pattern, FulowExtensions.LikeEscapeCharacter) ||
                                                    EF.Functions.ILike(c.JobNameInWorker, pattern, FulowExtensions.LikeEscapeCharacter) ||
                                                    EF.Functions.ILike(c.ExternalJobId, pattern, FulowExtensions.LikeEscapeCharacter));
                }
            }
        }

        // Jobs of inline workflow steps are listed only when asked for. An id finds any job.
        if (request.OwnerWorkflowId is Guid ownerWorkflowId)
            predicate = And(predicate, c => c.OwnerWorkflowId == ownerWorkflowId);
        else if (request.OwnedByWorkflow == true)
            predicate = And(predicate, c => c.OwnerWorkflowId != null);
        else if (!Guid.TryParse(request.SearchTerm, out _))
            predicate = And(predicate, c => c.OwnerWorkflowId == null);

        if (request.LastStatus is JobOccurrenceStatus lastStatus)
            predicate = And(predicate, c => c.Occurrences.OrderByDescending(o => o.CreatedAt).Select(o => (JobOccurrenceStatus?)o.Status).FirstOrDefault() == lastStatus);

        var total = request.PageNumber.HasValue && request.RowCount.HasValue ? await CountAsync(request, predicate, cancellationToken) : (int?)null;

        return await _scheduledjobRepository.GetAllAsync(request, condition: predicate, projection: ScheduledJobListDto.Projection, preCalculatedTotalCount: total, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Counts the way the repository does: the filters of the request name fields of the list item, not of the entity.
    /// </summary>
    private Task<int> CountAsync(GetScheduledJobListQuery request, Expression<Func<ScheduledJob, bool>> predicate, CancellationToken cancellationToken)
    {
        var key = (nameof(GetScheduledJobListQuery),
                   projectContext?.BypassFilter == false ? projectContext.ProjectId : (int?)null,
                   request.SearchTerm,
                   request.OwnerWorkflowId,
                   request.OwnedByWorkflow,
                   request.LastStatus,
                   JsonSerializer.Serialize(request.Filtering));

        return cache.CountAsync(key, () => _fulowDbContextAccessor.GetDbContext()
                                                                  .Set<ScheduledJob>()
                                                                  .Where(predicate ?? (_ => true))
                                                                  .Select(ScheduledJobListDto.Projection)
                                                                  .WithFiltering(request.Filtering)
                                                                  .CountAsync(cancellationToken));
    }

    private static Expression<Func<ScheduledJob, bool>> And(Expression<Func<ScheduledJob, bool>> left, Expression<Func<ScheduledJob, bool>> right)
        => left == null ? right : left.Append(right, ExpressionType.AndAlso);
}

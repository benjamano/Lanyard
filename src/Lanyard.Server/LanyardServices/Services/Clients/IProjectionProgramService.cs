using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Lanyard.Application.Services;

public interface IProjectionProgramService
{
    Task<Result<IEnumerable<ProjectionProgram>>> GetProjectionProgramsAsync();
    Task<Result<IEnumerable<ProjectionProgramStepTemplate>>> GetProjectionProgramStepTemplatesAsync();
    Task<Result<ProjectionProgramStepTemplate>> CreateProjectionProgramStepTemplateAsync(ProjectionProgramStepTemplate template);
    Task<Result<ProjectionProgramStepTemplate>> SaveProjectionProgramStepTemplateAsync(ProjectionProgramStepTemplate template);
    Task<Result<bool>> DeleteProjectionProgramStepTemplateAsync(Guid templateId);
    Task<Result<ProjectionProgram>> CreateProjectionProgramAsync(ProjectionProgram projectionProgram);
    Task<Result<bool>> SaveProjectionProgramStepsAsync(IEnumerable<ProjectionProgramStep> projectionProgramSteps);
    Task<Result<bool>> DeleteProjectionProgramStepAsync(Guid Id);
    Task<Result<ProjectionProgram>> GetProjectionProgramAsync(Guid projectionProgramId);
    Task<Result<bool>> DeleteProjectionProgramAsync(Guid projectionProgramId);
    Task<Result<bool>> TriggerProjectionProgramAsync(Guid projectionProgramId, Guid selectedClientId, int? displayIndex = null);

    /// <summary>
    /// Triggers a show, choosing how it repeats and whether it can be cut into. Fails without
    /// triggering when a higher-priority triggered show is playing on that display.
    /// </summary>
    /// <param name="withCues">Set off its scenes' lights, clips and music. Null means yes, except for a draft.</param>
    Task<Result<bool>> TriggerProjectionProgramAsync(Guid projectionProgramId, Guid selectedClientId, int? displayIndex, Lanyard.Shared.Projection.Shows.ShowTriggerRepeat repeat, Lanyard.Shared.Projection.Shows.ShowTriggerPriority priority, bool playDraft = false, bool? withCues = null);
}

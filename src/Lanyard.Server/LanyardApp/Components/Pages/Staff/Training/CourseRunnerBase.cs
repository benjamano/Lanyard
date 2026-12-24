using Lanyard.Infrastructure.DTO.Training;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Lanyard.App.Components.Pages.Staff.Training;

/// <summary>
/// What taking a course does, whichever look draws it: which section is open and which have been read
/// to the end, the time spent in each, and the quiz with its answers, marks and retries.
/// <see cref="CoursePlayer"/> draws it in the new look and <see cref="CourseWizardRunner"/> in the classic one.
/// </summary>
public abstract class CourseRunnerBase : ComponentBase, IAsyncDisposable
{
    [Inject] protected IJSRuntime JS { get; set; } = null!;

    [Parameter, EditorRequired] public Course Course { get; set; } = null!;

    [Parameter] public bool EnableScrollGate { get; set; } = true;

    // Where to open, and which sections have already been read to the end, for someone coming back
    // to a course they left part way (CourseResume works both out). Read once, when the player starts.
    [Parameter] public int StartStepIndex { get; set; }

    [Parameter] public IReadOnlyCollection<int>? ReadStepIndexes { get; set; }

    // Set for a course that is already finished: shown on the last step in place of the quiz, with
    // no Done button, so re-reading it can't submit another attempt.
    [Parameter] public RenderFragment? CompletedContent { get; set; }

    [Parameter, EditorRequired] public Func<Dictionary<Guid, Guid>, Task<QuizGradeResult?>> GradeQuizAsync { get; set; } = null!;

    [Parameter] public EventCallback<QuizGradeResult> OnPassed { get; set; }

    // (departedSectionId, arrivedSectionId, transitionTimeUtc). Null when the caller doesn't
    // care about timing (e.g. PreviewCourse.razor never sets this) - no separate "is preview"
    // flag is needed anywhere, the hook simply never fires. The timestamp is captured here, at
    // the moment the transition is detected, rather than later inside whatever DB write the
    // caller queues it behind - otherwise queued/serialized writes would record when the write
    // finally ran, not when the learner actually moved to the next section.
    [Parameter] public Action<Guid?, Guid?, DateTime>? OnSectionTransition { get; set; }

    protected CourseWalkthrough? walkthroughRef;
    protected ElementReference hostRef;
    protected int currentStepIndex;
    protected bool quizSubmitted;
    protected QuizGradeResult? lastGradeResult;
    protected int currentQuestionIndex;

    private readonly HashSet<int> readSections = [];
    private readonly Dictionary<Guid, Guid> selectedAnswers = [];
    private readonly Dictionary<Guid, List<CourseQuestionOption>> shuffledOptionsByQuestionId = [];
    private readonly Random optionShuffleRandom = new();
    private int lastCheckedStepIndex = -1;
    private int lastTrackedStepIndexForTiming = -1;
    private bool scrollGateAttached;
    private DotNetObjectReference<CourseRunnerBase>? scrollGateRef;
    private IJSObjectReference? scrollGateModule;

    // Whether the page measures how far each section has been scrolled, and starts the next at its top.
    protected virtual bool TracksScroll => EnableScrollGate;

    protected bool IsQuizStep => currentStepIndex == Course.Sections.Count;

    // The tour only ever opens from the page's How this works button.
    public void StartWalkthrough()
    {
        walkthroughRef?.Start();
        StateHasChanged();
    }

    protected override void OnInitialized()
    {
        currentStepIndex = Math.Clamp(StartStepIndex, 0, Course.Sections.Count);

        foreach (int index in ReadStepIndexes ?? [])
        {
            readSections.Add(index);
        }
    }

    // Not in OnAfterRenderAsync: the time is taken here, before anything there waits for the browser.
    protected override void OnAfterRender(bool firstRender)
    {
        if (currentStepIndex != lastTrackedStepIndexForTiming)
        {
            Guid? departedSectionId = SectionIdForStep(lastTrackedStepIndexForTiming);
            Guid? arrivedSectionId = SectionIdForStep(currentStepIndex);
            lastTrackedStepIndexForTiming = currentStepIndex;

            if (departedSectionId.HasValue || arrivedSectionId.HasValue)
            {
                OnSectionTransition?.Invoke(departedSectionId, arrivedSectionId, DateTime.UtcNow);
            }
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!TracksScroll)
        {
            return;
        }

        if (!scrollGateAttached)
        {
            scrollGateAttached = true;
            lastCheckedStepIndex = currentStepIndex;
            scrollGateRef = DotNetObjectReference.Create(this);
            scrollGateModule = await JS.InvokeAsync<IJSObjectReference>("import", "./js/trainingScrollGate.js");
            await scrollGateModule.InvokeVoidAsync("trainingScrollGate.attach", hostRef, scrollGateRef, currentStepIndex);

            // Moved on while the script was loading: it is still measuring the section before.
            if (currentStepIndex == lastCheckedStepIndex)
            {
                return;
            }
        }

        if (scrollGateModule is not null && currentStepIndex != lastCheckedStepIndex)
        {
            lastCheckedStepIndex = currentStepIndex;
            await scrollGateModule.InvokeVoidAsync("trainingScrollGate.resetForStep", currentStepIndex);
        }
    }

    // stepIndex is the step the JS module measured for. When a shorter section is swapped in the
    // browser clamps scrollTop and fires a scroll event that genuinely reads "at bottom" - but for
    // the section the user is leaving, not the one arriving. Discarding any report that doesn't
    // match the step this component currently believes is active stops that clamp from unlocking
    // an unread section.
    [JSInvokable]
    public void OnScrollGateChanged(int stepIndex, bool isAtBottom)
    {
        if (stepIndex != currentStepIndex || !isAtBottom)
        {
            return;
        }

        if (!IsQuizStep && readSections.Add(currentStepIndex))
        {
            InvokeAsync(StateHasChanged);
        }
    }

    protected bool IsRead(int stepIndex) => readSections.Contains(stepIndex);

    // Whether Next is still off because the section hasn't been scrolled to its end.
    protected bool IsLocked(int stepIndex) =>
        EnableScrollGate && stepIndex < Course.Sections.Count && !IsRead(stepIndex);

    protected async Task SubmitQuizAsync()
    {
        QuizGradeResult? result = await GradeQuizAsync(selectedAnswers);

        if (result is null)
        {
            return;
        }

        lastGradeResult = result;
        quizSubmitted = true;

        if (result.Passed)
        {
            await OnPassed.InvokeAsync(result);
        }
    }

    // The right answers stay; the wrong ones are cleared and the first of them is opened.
    protected void RetryQuiz()
    {
        if (lastGradeResult is not null)
        {
            QuizRetry.ClearIncorrect(selectedAnswers, lastGradeResult);
        }

        quizSubmitted = false;
        lastGradeResult = null;
        currentQuestionIndex = QuizRetry.FirstUnansweredIndex([.. Course.Questions.Select(x => x.Id)], selectedAnswers);
    }

    protected List<CourseQuestionOption> GetDisplayOptions(CourseQuestion question)
    {
        if (!shuffledOptionsByQuestionId.TryGetValue(question.Id, out List<CourseQuestionOption>? options))
        {
            options = [.. question.Options];

            for (int i = options.Count - 1; i > 0; i--)
            {
                int j = optionShuffleRandom.Next(i + 1);
                (options[i], options[j]) = (options[j], options[i]);
            }

            shuffledOptionsByQuestionId[question.Id] = options;
        }

        return options;
    }

    protected Guid GetSelectedOptionId(Guid questionId) =>
        selectedAnswers.TryGetValue(questionId, out Guid optionId) ? optionId : Guid.Empty;

    protected void SetSelectedOptionId(Guid questionId, Guid optionId) => selectedAnswers[questionId] = optionId;

    protected bool WasQuestionCorrect(Guid questionId) =>
        lastGradeResult?.QuestionResults.FirstOrDefault(x => x.QuestionId == questionId)?.WasCorrect ?? false;

    protected static string QuestionElementId(Guid questionId) => $"quiz-question-{questionId:N}";

    private Guid? SectionIdForStep(int stepIndex) =>
        stepIndex >= 0 && stepIndex < Course.Sections.Count ? Course.Sections[stepIndex].Id : null;

    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        if (scrollGateModule is not null)
        {
            try
            {
                await scrollGateModule.InvokeVoidAsync("trainingScrollGate.dispose");
                await scrollGateModule.DisposeAsync();
            }
            catch (JSDisconnectedException) { }
            catch (InvalidOperationException) { }
        }

        scrollGateRef?.Dispose();
    }
}

using System.Text.RegularExpressions;
using Lanyard.App.Components.Layout;
using Lanyard.App.Components.Pages.Staff.Training;
using Lanyard.Infrastructure.DTO.Training;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Which sections of a course can be opened, and what the quiz does after it's marked. The classic
// look's player shares all of this through CourseRunnerBase.
[TestClass]
public class CoursePlayerIntegrationTests
{
    // See LySkeletonIntegrationTests: a component needs the app's own services to be rendered.
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    public sealed class Player : CoursePlayer
    {
        public void Answer(CourseQuestion question, int option) => SetSelectedOptionId(question.Id, question.Options.ElementAt(option).Id);

        public async Task SubmitAsync()
        {
            await SubmitQuizAsync();
            StateHasChanged();
        }

        public void Retry()
        {
            RetryQuiz();
            StateHasChanged();
        }

        public void OpenQuestion(int index)
        {
            currentQuestionIndex = index;
            StateHasChanged();
        }
    }

    private static Course NewCourse(int sections, int questions) => new()
    {
        Name = "Lifting",
        PassMarkPercent = 80,
        Sections = [.. Enumerable.Range(1, sections).Select(i => new CourseSection { Id = Guid.NewGuid(), CourseId = Guid.Empty, Title = $"Part {i}", BodyHtml = $"<p>Text {i}</p>" })],
        Questions = [.. Enumerable.Range(1, questions).Select(i => new CourseQuestion
        {
            Id = Guid.NewGuid(),
            CourseId = Guid.Empty,
            QuestionText = $"Question {i}",
            Options = [.. new[] { "Right", "Wrong" }.Select(x => new CourseQuestionOption { Id = Guid.NewGuid(), QuestionId = Guid.Empty, OptionText = $"{x} {i}", IsCorrect = x == "Right", IsActive = true })]
        })]
    };

    private static QuizGradeResult Grade(Course course, Dictionary<Guid, Guid> answers)
    {
        List<QuizQuestionResult> marks = [.. course.Questions.Select(q => new QuizQuestionResult(q.Id,
            answers.TryGetValue(q.Id, out Guid given) && q.Options.Single(o => o.IsCorrect).Id == given))];
        int score = marks.Count(x => x.WasCorrect) * 100 / marks.Count;
        return new QuizGradeResult(score, score >= course.PassMarkPercent, 1, marks);
    }

    private static async Task WithPlayerAsync(Course course, int startAt, Func<Player, Func<string>, Task> test)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Player? player = null;

            RenderFragment component = builder =>
            {
                builder.OpenComponent<Player>(0);
                builder.AddComponentParameter(1, nameof(Player.Course), course);
                builder.AddComponentParameter(2, nameof(Player.StartStepIndex), startAt);
                builder.AddComponentParameter(3, nameof(Player.ReadStepIndexes), (IReadOnlyCollection<int>)[.. Enumerable.Range(0, startAt)]);
                builder.AddComponentParameter(4, nameof(Player.GradeQuizAsync),
                    (Func<Dictionary<Guid, Guid>, Task<QuizGradeResult?>>)(answers => Task.FromResult<QuizGradeResult?>(Grade(course, answers))));
                builder.AddComponentReferenceCapture(5, x => player = (Player)x);
                builder.CloseComponent();
            };

            ParameterView cascade = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingValue<UiPreference>.Value)] = new UiPreference(true),
                [nameof(CascadingValue<UiPreference>.ChildContent)] = component
            });

            HtmlRootComponent root = await renderer.RenderComponentAsync<CascadingValue<UiPreference>>(cascade);

            await test(player!, root.ToHtmlString);
        });
    }

    private static string[] Locked(string html) =>
        [.. Regex.Matches(html, """<button[^>]*class="ly-section-item"[^>]*>.*?</button>""", RegexOptions.Singleline)
            .Where(x => Regex.IsMatch(x.Value, "^<button[^>]* disabled"))
            .Select(x => Regex.Match(x.Value, "Part [0-9]+|Quiz").Value)];

    private static bool HasButton(string html, string label) =>
        Regex.IsMatch(html, $"""<button[^>]*>(?:(?!</button>).)*{label}""", RegexOptions.Singleline);

    [TestMethod]
    public async Task ASectionOpensOnceTheOneBeforeIsRead() =>
        await WithPlayerAsync(NewCourse(3, 1), 0, (player, html) =>
        {
            CollectionAssert.AreEqual(new[] { "Part 2", "Part 3", "Quiz" }, Locked(html()));

            player.OnScrollGateChanged(0, false);
            CollectionAssert.AreEqual(new[] { "Part 2", "Part 3", "Quiz" }, Locked(html()));

            player.OnScrollGateChanged(0, true);
            CollectionAssert.AreEqual(new[] { "Part 3", "Quiz" }, Locked(html()));
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task AReportForAnotherSection_UnlocksNothing() =>
        await WithPlayerAsync(NewCourse(3, 1), 1, (player, html) =>
        {
            CollectionAssert.AreEqual(new[] { "Part 3", "Quiz" }, Locked(html()));

            player.OnScrollGateChanged(0, true);
            player.OnScrollGateChanged(2, true);
            CollectionAssert.AreEqual(new[] { "Part 3", "Quiz" }, Locked(html()));
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task AFailedQuiz_SaysWhatWasWrong_AndTryAgainOpensIt()
    {
        Course course = NewCourse(1, 2);

        await WithPlayerAsync(course, 1, async (player, html) =>
        {
            player.Answer(course.Questions.ElementAt(0), 0);
            player.Answer(course.Questions.ElementAt(1), 1);
            await player.SubmitAsync();

            StringAssert.Contains(html(), "You scored 50%. The pass mark is 80%.");
            StringAssert.Contains(html(), "Your answer: Wrong 2");
            Assert.IsFalse(html().Contains("Your answer: Right 1"));
            Assert.IsTrue(HasButton(html(), "Try again"));

            player.Retry();

            StringAssert.Contains(html(), "Quiz, question 2 of 2");
            Assert.IsFalse(html().Contains("is-chosen"));

            player.OpenQuestion(0);
            StringAssert.Contains(html(), "is-chosen");
        });
    }

    [TestMethod]
    public async Task ACourseWithNoSections_CanGoBackAQuestion()
    {
        Course course = NewCourse(0, 2);

        await WithPlayerAsync(course, 0, async (player, html) =>
        {
            Assert.IsFalse(HasButton(html(), "Previous"));

            player.OpenQuestion(1);
            Assert.IsTrue(HasButton(html(), "Previous"));

            await player.SubmitAsync();
            Assert.IsFalse(HasButton(html(), "Read the course again"));
            Assert.IsTrue(HasButton(html(), "Try again"));
        });
    }
}

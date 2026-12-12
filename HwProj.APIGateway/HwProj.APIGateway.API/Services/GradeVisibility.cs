using System.Collections.Generic;
using System.Linq;
using HwProj.APIGateway.API.Models.Tasks;
using HwProj.Models.CoursesService;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.Models.SolutionsService;

namespace HwProj.APIGateway.API.Services;

/// <summary>Применяется только к ответам Gateway: внутренние сервисы сохраняют точные баллы.</summary>
public static class GradeVisibility
{
    public static IEnumerable<HomeworkTaskViewModel> HiddenTasks(CourseDTO course, string? viewerId) =>
        course.MentorIds.Contains(viewerId)
            ? Enumerable.Empty<HomeworkTaskViewModel>()
            : course.Homeworks.Where(h => h.Tags.Contains(HomeworkTags.HideRatings))
                .SelectMany(h => h.Tasks);

    public static HashSet<long> HiddenTaskIds(CourseDTO course, string? viewerId) =>
        HiddenTasks(course, viewerId).Select(t => t.Id).ToHashSet();

    public static void HideMaxRatings(IEnumerable<HomeworkTaskViewModel> tasks)
    {
        foreach (var task in tasks) task.MaxRating = null;
    }

    public static void Apply(SolutionDto solution, ISet<long> hiddenTaskIds)
    {
        if (!hiddenTaskIds.Contains(solution.TaskId)) return;
        solution.Rating = null;
        solution.State = HiddenState(solution.State);
        solution.LecturerComment = RemoveCriteriaScores(solution.LecturerComment);
    }

    public static void Apply(IEnumerable<TaskDeadlineView> deadlines)
    {
        foreach (var item in deadlines)
        {
            if (!item.Deadline.Tags.Contains(HomeworkTags.HideRatings)) continue;
            item.Rating = null;
            item.Deadline.MaxRating = null;
            if (item.SolutionState is { } state) item.SolutionState = HiddenState(state);
        }
    }

    // Final выдаётся при максимальном балле и мог бы раскрыть его.
    private static SolutionState HiddenState(SolutionState state) =>
        state == SolutionState.Final ? SolutionState.Rated : state;

    public static void Apply(IEnumerable<StudentSolutionsTableDto> statistics, ISet<long> hiddenTaskIds)
    {
        foreach (var student in statistics)
        foreach (var homework in student.Homeworks)
        foreach (var task in homework.Tasks)
        foreach (var solution in task.Solutions)
            Apply(solution, hiddenTaskIds);
    }

    public static string RemoveCriteriaScores(string comment)
    {
        if (string.IsNullOrEmpty(comment)) return comment;
        return SolutionCommentUtils.WithoutCriterionScores(comment);
    }
}

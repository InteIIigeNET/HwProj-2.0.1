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

    public static bool IsHidden(CourseDTO course, string? viewerId, long taskId) =>
        HiddenTasks(course, viewerId).Any(t => t.Id == taskId);

    public static void HideMaxRatings(IEnumerable<HomeworkTaskViewModel> tasks)
    {
        foreach (var task in tasks)
        {
            task.MaxRating = null;
            if (task.Criteria == null) continue;
            foreach (var criterion in task.Criteria) criterion.MaxPoints = null;
        }
    }

    public static void HideRating(SolutionDto solution)
    {
        solution.Rating = null;
        solution.State = HiddenState(solution.State);
        solution.LecturerComment = SolutionCommentUtils.WithoutCriterionScores(solution.LecturerComment, keepCriterionNames: true);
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

    /// <summary>Скрывает все попытки и возвращает ID задач для фильтрации максимумов и данных графиков.</summary>
    public static IReadOnlySet<long> ApplyToStatistics(IEnumerable<StudentSolutionsTableDto> statistics,
        IEnumerable<HomeworkTaskViewModel> hiddenTasks)
    {
        var hiddenTaskIds = hiddenTasks.Select(t => t.Id).ToHashSet();
        if (hiddenTaskIds.Count == 0) return hiddenTaskIds;

        var tasks = statistics.SelectMany(s => s.Homeworks).SelectMany(h => h.Tasks);
        foreach (var task in tasks)
        {
            if (!hiddenTaskIds.Contains(task.Id)) continue;
            foreach (var solution in task.Solutions) HideRating(solution);
        }
        return hiddenTaskIds;
    }
}

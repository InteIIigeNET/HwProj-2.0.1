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

    public static bool IsHidden(CourseDTO course, string? viewerId, long taskId)
    {
        var homework = course.Homeworks.FirstOrDefault(h => h.Tasks.Any(t => t.Id == taskId));
        // Если задача не попала в доступную пользователю часть курса, баллы не показываем.
        return homework == null ||
               (homework.Tags.Contains(HomeworkTags.HideRatings) && !course.MentorIds.Contains(viewerId));
    }

    public static void HideMaxRating(HomeworkTaskViewModel task)
    {
        task.MaxRating = null;
        if (task.Criteria == null) return;
        foreach (var criterion in task.Criteria) criterion.MaxPoints = null;
    }

    public static void HideMaxRatings(IEnumerable<HomeworkTaskViewModel> tasks)
    {
        foreach (var task in tasks) HideMaxRating(task);
    }

    public static void HideRating(SolutionDto solution)
    {
        solution.Rating = null;
        solution.State = HiddenState(solution.State);
        solution.LecturerComment = SolutionCommentUtils.WithoutCriterionScores(solution.LecturerComment, keepCriterionNames: true);
    }

    public static void ApplyToDeadlines(IEnumerable<TaskDeadlineView> deadlines)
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

    /// <summary>Скрывает максимумы и баллы всех попыток. Для графиков возвращает ID скрытых задач.</summary>
    public static IReadOnlySet<long> ApplyToStatistics(CourseDTO course, string? viewerId,
        IEnumerable<StudentSolutionsTableDto> statistics)
    {
        var hiddenTaskIds = new HashSet<long>();
        foreach (var task in HiddenTasks(course, viewerId))
        {
            HideMaxRating(task);
            hiddenTaskIds.Add(task.Id);
        }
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

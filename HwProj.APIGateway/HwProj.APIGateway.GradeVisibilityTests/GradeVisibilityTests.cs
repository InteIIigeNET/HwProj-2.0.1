using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using HwProj.APIGateway.API.Controllers;
using HwProj.APIGateway.API.Services;
using HwProj.APIGateway.API.Models.Statistics;
using HwProj.Models.AuthService.DTO;
using HwProj.Models.CoursesService;
using HwProj.Models.CoursesService.DTO;
using HwProj.Models.StatisticsService;
using HwProj.Models.NotificationsService;
using HwProj.Models.Roles;
using HwProj.NotificationsService.Client;
using HwProj.APIGateway.API.Models;
using HwProj.AuthService.Client;
using HwProj.CoursesService.Client;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.Models.SolutionsService;
using HwProj.SolutionsService.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;

namespace HwProj.APIGateway.GradeVisibilityTests;

public class GradeVisibilityTests
{
    private static ControllerContext Viewer(string id) => new ControllerContext
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("_id", id) }, "test"))
        }
    };

    private static CourseDTO Course(bool hide) => new CourseDTO
    {
        Id = 1, MentorIds = new[] { "mentor" },
        CourseMates = new[] { new CourseMateViewModel { StudentId = "student", IsAccepted = true } },
        Homeworks = new[] { new HomeworkViewModel
        {
            Id = 2, CourseId = 1,
            Tags = hide ? new List<string> { HomeworkTags.HideRatings } : new List<string>(),
            Tasks = new List<HomeworkTaskViewModel> { new HomeworkTaskViewModel
            {
                Id = 3, MaxRating = 10, Tags = hide ? new[] { HomeworkTags.HideRatings } : Array.Empty<string>(),
                Criteria = new List<CriterionViewModel>
                {
                    new() { Name = "Код", MaxPoints = 10 },
                    new() { Name = "Срок", Type = CriterionType.Deadline, MaxPoints = 3 }
                }
            } }
        } }
    };

    [TestCase("student", true, true)]
    [TestCase("student", false, false)]
    [TestCase("mentor", true, false)]
    [TestCase("other-course-teacher", true, true)]
    public void PolicyDependsOnHomeworkAndCourseMembership(string viewer, bool setting, bool hidden)
    {
        Assert.That(GradeVisibility.IsHidden(Course(setting), viewer, 3), Is.EqualTo(hidden));
    }

    [TestCase("student", true, null)]
    [TestCase("student", false, 10)]
    [TestCase("mentor", true, 10)]
    [TestCase("other-course-teacher", true, null)]
    public async Task CourseHomeworkAndTaskRespectTheSameMaximum(string viewer, bool hide, int? expected)
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseView(1)).ReturnsAsync(Course(hide));
        courses.Setup(c => c.GetHomework(2)).ReturnsAsync(Course(hide).Homeworks[0]);
        courses.Setup(c => c.GetTask(3, true)).ReturnsAsync(Course(hide).Homeworks[0].Tasks[0]);
        courses.Setup(c => c.GetCourseLecturersIds(1)).ReturnsAsync(new[] { "mentor" });
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(Course(hide));
        var auth = new Mock<IAuthServiceClient>();
        auth.Setup(a => a.GetAccountsData(It.IsAny<string[]>())).ReturnsAsync(new AccountDataDto[] { null });
        var courseController = new CoursesController(courses.Object, auth.Object, null, null) { ControllerContext = Viewer(viewer) };
        var homeworkController = new HomeworksController(courses.Object) { ControllerContext = Viewer(viewer) };
        var taskController = new TasksController(courses.Object) { ControllerContext = Viewer(viewer) };

        var course = (OkObjectResult)await courseController.GetCourseData(1);
        var homework = (OkObjectResult)await homeworkController.GetHomework(2);
        var task = (OkObjectResult)await taskController.GetTask(3, true);
        foreach (var item in new[]
        {
            ((CourseViewModel)course.Value).Homeworks[0].Tasks[0],
            ((HomeworkViewModel)homework.Value).Tasks[0],
            (HomeworkTaskViewModel)task.Value
        })
        {
            Assert.That(item.MaxRating, Is.EqualTo(expected));
            Assert.That(item.Criteria.Select(c => c.Name), Is.EqualTo(new[] { "Код", "Срок" }));
            Assert.That(item.Criteria.Select(c => c.MaxPoints), Is.EqualTo(
                expected.HasValue ? new int?[] { 10, 3 } : new int?[] { null, null }));
        }
        if (!hide)
        {
            courses.Verify(c => c.GetCourseLecturersIds(1), Times.Never);
            courses.Verify(c => c.GetCourseByTask(3), Times.Never);
        }
    }

    [TestCase(SolutionState.Rated, SolutionState.Rated)]
    [TestCase(SolutionState.Final, SolutionState.Rated)]
    [TestCase(SolutionState.Posted, SolutionState.Posted)]
    [TestCase(SolutionState.RequiresRevision, SolutionState.RequiresRevision)]
    public void HiddenResponseKeepsReviewInformationWithoutNumericScore(SolutionState state, SolutionState expected)
    {
        var solution = new SolutionDto
        {
            Id = 4, TaskId = 3, Rating = 7, State = state,
            LecturerComment = "Исправьте обработку ошибок.\n\n| Критерий оценивания | Баллы |\n| --- | --- |\n| Код | 7 / 10 |\n| Доп. оценка | 0 |"
        };
        GradeVisibility.HideRating(solution);
        var response = new GetSolutionModel(solution, null, null);
        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        Assert.That(document.RootElement.GetProperty("rating").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(document.RootElement.TryGetProperty("isRatingHidden", out _), Is.False);
        Assert.That(document.RootElement.TryGetProperty("requiresRevision", out _), Is.False);
        Assert.That(response.State, Is.EqualTo(expected));
        Assert.That(response.LecturerComment, Is.EqualTo("Исправьте обработку ошибок."));
    }

    [Test]
    public void HiddenRatingRemovesCriteriaTableAndPreservesFollowingComment()
    {
        var solution = new SolutionDto
        {
            LecturerComment = "| Критерий оценивания | Баллы |\n| --- | --- |\n" +
                "| Задача 2 | 4 / 8 |\n| Дедлайн (сдано позже на 2 дня) | -3 |\n" +
                "| Срок (сдано вовремя) | ✅ |\n| Доп. оценка | 1 |\n\nПроверьте пример 5."
        };
        GradeVisibility.HideRating(solution);
        Assert.That(solution.LecturerComment, Is.EqualTo("Проверьте пример 5."));
    }

    [Test]
    public void HiddenRatingWithoutTeacherCommentLeavesNoTable()
    {
        var solution = new SolutionDto
        {
            LecturerComment = "| Критерий оценивания | Баллы |\r\n| --- | --- |\r\n| Код | 7 / 10 |"
        };
        GradeVisibility.HideRating(solution);
        Assert.That(solution.LecturerComment, Is.Empty);
    }

    private static StudentSolutionsTableDto[] Statistics(params StudentSolutionsTableTaskDto[] tasks) =>
        new[]
        {
            new StudentSolutionsTableDto
            {
                StudentId = "student",
                Homeworks = new List<StudentSolutionsTableHomeworkDto>
                {
                    new StudentSolutionsTableHomeworkDto { Id = 2, Tasks = tasks.ToList() }
                }
            }
        };

    [Test]
    public void NestedStatisticsRedactsAllAttemptsOfHiddenTaskOnly()
    {
        var first = new SolutionDto { TaskId = 3, Rating = 8, State = SolutionState.RequiresRevision };
        var retry = new SolutionDto { TaskId = 3, Rating = 10, State = SolutionState.Final };
        var visible = new SolutionDto { TaskId = 9, Rating = 6, State = SolutionState.Final };
        var rows = Statistics(
            new StudentSolutionsTableTaskDto { Id = 3, Solutions = { first, retry } },
            new StudentSolutionsTableTaskDto { Id = 9, Solutions = { visible } });
        var course = Course(true);
        course.Homeworks = new[] { course.Homeworks[0], new HomeworkViewModel
        {
            Id = 8, Tasks = { new HomeworkTaskViewModel { Id = 9, MaxRating = 6 } }
        } };
        var visibleTaskIds = GradeVisibility.ApplyToStatistics(course, "student", rows);
        Assert.That(visibleTaskIds, Is.EquivalentTo(new[] { 9L }));
        var hiddenTask = course.Homeworks[0].Tasks[0];
        Assert.That(hiddenTask.MaxRating, Is.Null);
        Assert.That(hiddenTask.Criteria.All(c => c.MaxPoints == null), Is.True);
        Assert.That(first.Rating, Is.Null);
        Assert.That(first.State, Is.EqualTo(SolutionState.RequiresRevision));
        Assert.That(retry.Rating, Is.Null);
        Assert.That(retry.State, Is.EqualTo(SolutionState.Rated));
        Assert.That(visible.Rating, Is.EqualTo(6));
        Assert.That(visible.State, Is.EqualTo(SolutionState.Final));
    }

    [TestCase("student", true)]
    [TestCase("mentor", false)]
    [TestCase("student", false, false)]
    public async Task StudentSolutionPageHidesMaximumAlongWithScore(string viewer, bool hidden, bool hideRatings = true)
    {
        const string comment = "Проверьте цикл.\n\n| Критерий оценивания | Баллы |\n| --- | --- |\n| Код | 0 / 10 |";
        var course = Course(hideRatings);
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(course);
        var auth = new Mock<IAuthServiceClient>();
        auth.Setup(a => a.GetAccountsData(It.IsAny<string[]>())).ReturnsAsync(Array.Empty<AccountDataDto>());
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetCourseStatistics(1, viewer)).ReturnsAsync(() => Statistics(
            new StudentSolutionsTableTaskDto
            {
                Id = 3, Solutions = { new SolutionDto { TaskId = 3, Rating = 0, State = SolutionState.Rated, LecturerComment = comment } }
            }));
        var controller = new SolutionsController(solutions.Object, auth.Object, courses.Object)
            { ControllerContext = Viewer(viewer) };
        var result = (OkObjectResult)await controller.GetStudentSolution(3, "student");
        var json = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var task = json.GetProperty("taskSolutions")[0].GetProperty("homeworkSolutions")[0].GetProperty("studentSolutions")[0];
        Assert.That(task.GetProperty("maxRating").GetRawText(), Is.EqualTo(hidden ? "null" : "10"));
        Assert.That(task.GetProperty("solutions")[0].GetProperty("rating").GetRawText(), Is.EqualTo(hidden ? "null" : "0"));
        Assert.That(task.GetProperty("solutions")[0].GetProperty("lecturerComment").GetString(),
            Is.EqualTo(hidden ? "Проверьте цикл." : comment));
    }

    [Test]
    public async Task MissingStudentStatisticsReturnNotFound()
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(Course(true));
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetCourseStatistics(1, "student")).ReturnsAsync(Array.Empty<StudentSolutionsTableDto>());
        var controller = new SolutionsController(solutions.Object, Mock.Of<IAuthServiceClient>(), courses.Object)
            { ControllerContext = Viewer("student") };

        Assert.That(await controller.GetStudentSolution(3, "student"), Is.TypeOf<NotFoundResult>());
    }

    [TestCase("student", true)]
    [TestCase("mentor", false)]
    [TestCase("student", true, true)]
    public async Task StatisticsAndChartsApplyTheSamePrivacyRule(string viewer, bool hidden, bool taskFilteredOut = false)
    {
        var course = Course(true);
        if (taskFilteredOut) course.Homeworks[0].Tasks.Clear();
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseById(1)).ReturnsAsync(course);
        courses.Setup(c => c.GetMentorsToAssignedStudents(1)).ReturnsAsync(Array.Empty<MentorToAssignedStudentsDTO>());
        var auth = new Mock<IAuthServiceClient>();
        auth.Setup(a => a.GetAccountsData(It.IsAny<string[]>())).ReturnsAsync(new[] { new AccountDataDto("student", "Test", "Student", "student@example.test", "Student", false) });
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetCourseStatistics(1, viewer)).ReturnsAsync(() => Statistics(
            new StudentSolutionsTableTaskDto
            {
                Id = 3, Solutions = { new SolutionDto { Id = 4, TaskId = 3, Rating = 8 } }
            }));
        solutions.Setup(s => s.GetBenchmarkStatistics(1)).ReturnsAsync(new StatisticsCourseStudentsBenchmarkDTO
        {
            AverageStudentSolutions = new[] { new StatisticsCourseMeasureSolutionModel { TaskId = 3, Rating = 8 } },
            BestStudentSolutions = new[] { new StatisticsCourseMeasureSolutionModel { TaskId = 3, Rating = 10 } }
        });
        var controller = new StatisticsController(solutions.Object, auth.Object, courses.Object) { ControllerContext = Viewer(viewer) };
        var statsResult = (OkObjectResult)await controller.GetCourseStatistics(1);
        var row = ((IEnumerable<StatisticsCourseMatesModel>)statsResult.Value).Single();
        Assert.That(row.Homeworks[0].Tasks[0].Solutions[0].Rating, Is.EqualTo(hidden ? null : (int?)8));
        var chartResult = (OkObjectResult)await controller.GetChartStatistics(1);
        var chart = (AdvancedCourseStatisticsViewModel)chartResult.Value;
        Assert.That(chart.AverageStudentSolutions.Length, Is.EqualTo(hidden ? 0 : 1));
        Assert.That(chart.BestStudentSolutions.Length, Is.EqualTo(hidden ? 0 : 1));
        var json = JsonSerializer.SerializeToElement(chart, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.That(json.TryGetProperty("hiddenTaskIds", out _), Is.False);
        var attempt = json.GetProperty("studentStatistics")[0].GetProperty("homeworks")[0]
            .GetProperty("tasks")[0].GetProperty("solutions")[0];
        Assert.That(attempt.TryGetProperty("isRatingHidden", out _), Is.False);
        Assert.That(attempt.GetProperty("rating").GetRawText(), Is.EqualTo(hidden ? "null" : "8"));
        if (taskFilteredOut) Assert.That(chart.Homeworks[0].Tasks, Is.Empty);
        else Assert.That(chart.Homeworks[0].Tasks[0].MaxRating, Is.EqualTo(hidden ? null : (int?)10));
    }

    [TestCase("student", 7, true)]
    [TestCase("mentor", 7, false)]
    [TestCase("mentor", 0, false)]
    [TestCase("mentor", null, true)]
    public async Task AchievementRequiresVisibleScore(string viewer, int? rating, bool hidden)
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(Course(true));
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetTaskSolutionStatistics(1, 3)).ReturnsAsync(new[] { new StudentSolutionsDto
        {
            StudentId = "student", Solutions = new[] { new SolutionDto
            {
                Id = 4, TaskId = 3, StudentId = "student", Rating = rating, State = SolutionState.Rated
            } }
        } });
        var controller = new SolutionsController(solutions.Object, Mock.Of<IAuthServiceClient>(), courses.Object)
            { ControllerContext = Viewer(viewer) };
        var response = (OkObjectResult)await controller.GetSolutionAchievement(3, 4);
        Assert.That(response.Value == null, Is.EqualTo(hidden));
    }

    [Test]
    public async Task StudentDeadlinesUseEachTasksTagsWithoutLoadingCourses()
    {
        var courses = new Mock<ICoursesServiceClient>();
        var due = DateTime.UtcNow.AddDays(1);
        courses.Setup(c => c.GetTaskDeadlines()).ReturnsAsync(new[]
        {
            new TaskDeadlineDto { TaskId = 3, MaxRating = 10, Tags = new[] { HomeworkTags.BonusTask, HomeworkTags.HideRatings }, DeadlineDate = due },
            new TaskDeadlineDto { TaskId = 4, MaxRating = 10, Tags = Array.Empty<string>(), DeadlineDate = due },
            new TaskDeadlineDto { TaskId = 5, MaxRating = 10, Tags = new[] { HomeworkTags.HideRatings }, DeadlineDate = due },
            new TaskDeadlineDto { TaskId = 6, Tags = new[] { HomeworkTags.HideRatings }, DeadlineDate = due },
            new TaskDeadlineDto { TaskId = 7, Tags = new[] { HomeworkTags.HideRatings }, DeadlineDate = due }
        });
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetLastTaskSolutions(It.IsAny<long[]>(), "student")).ReturnsAsync(new SolutionDto[]
        {
            new SolutionDto { TaskId = 3, Rating = 10, State = SolutionState.Final },
            new SolutionDto { TaskId = 4, Rating = 10, State = SolutionState.Final },
            null,
            new SolutionDto { TaskId = 6, Rating = 0, State = SolutionState.Posted },
            new SolutionDto { TaskId = 7, Rating = 7, State = SolutionState.RequiresRevision }
        });
        var controller = new AccountController(Mock.Of<IAuthServiceClient>(), courses.Object, solutions.Object)
            { ControllerContext = Viewer("student") };
        var response = (OkObjectResult)await controller.GetUserData();
        var deadlines = ((UserDataDto)response.Value).TaskDeadlines;

        var json = JsonSerializer.SerializeToElement(deadlines, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var item in json.EnumerateArray())
        {
            var maximum = item.GetProperty("deadline").GetProperty("taskId").GetInt64() == 4 ? "10" : "null";
            Assert.That(item.TryGetProperty("isRatingHidden", out _), Is.False);
            Assert.That(item.GetProperty("maxRating").GetRawText(), Is.EqualTo(maximum));
            Assert.That(item.GetProperty("deadline").GetProperty("maxRating").GetRawText(), Is.EqualTo(maximum));
        }
        Assert.That(deadlines[0].Rating, Is.Null);
        Assert.That(deadlines[0].SolutionState, Is.EqualTo(SolutionState.Rated));
        Assert.That(deadlines[1].Rating, Is.EqualTo(10));
        Assert.That(deadlines[1].SolutionState, Is.EqualTo(SolutionState.Final));
        Assert.That(deadlines[2].SolutionState, Is.Null);
        Assert.That(deadlines[3].SolutionState, Is.EqualTo(SolutionState.Posted));
        Assert.That(deadlines[3].Rating, Is.Null);
        Assert.That(deadlines[4].SolutionState, Is.EqualTo(SolutionState.RequiresRevision));
        Assert.That(deadlines[4].Rating, Is.Null);
        courses.Verify(c => c.GetCourseByTask(It.IsAny<long>()), Times.Never);
    }

    [Test]
    public async Task LecturerAccountSkipsStudentDeadlines()
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetAllUserCourses()).ReturnsAsync(Array.Empty<CourseDTO>());
        var controller = new AccountController(Mock.Of<IAuthServiceClient>(), courses.Object, Mock.Of<ISolutionsServiceClient>())
            { ControllerContext = Viewer("mentor") };
        var identity = (ClaimsIdentity)controller.User.Identity;
        identity.AddClaim(new Claim(ClaimTypes.Role, Roles.LecturerRole));

        var response = (OkObjectResult)await controller.GetUserData();
        Assert.That(((UserDataDto)response.Value).TaskDeadlines, Is.Empty);
        courses.Verify(c => c.GetTaskDeadlines(), Times.Never);
    }

    [TestCase("student", true)]
    [TestCase("mentor", false)]
    [TestCase("student", true, true)]
    [TestCase("mentor", false, true)]
    public async Task ExistingNotificationCannotRevealPreviouslyStoredScore(string viewer, bool hidden, bool redesigned = false)
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(Course(true));
        var note = new NotificationViewModel
        {
            Sender = "SolutionService",
            Body = redesigned
                ? "<b>Оценка обновлена</b><br/>Задача <a href='/courses/1/homeworks?taskId=3'>Задача</a><br/>Оценка: 7/10\n| Код | 7 |"
                : "Задача <a href='/courses/1/homeworks?taskId=3'>Задача</a> оценена на <b>7/10</b>.\n| Критерий оценивания | Баллы |\n| Код | 7 |"
        };
        var notifications = new Mock<INotificationsServiceClient>();
        notifications.Setup(n => n.Get(viewer)).ReturnsAsync(new[] { new CategorizedNotifications
        {
            SeenNotifications = new[] { note }, NotSeenNotifications = Array.Empty<NotificationViewModel>()
        } });
        var controller = new NotificationsController(notifications.Object, courses.Object) { ControllerContext = Viewer(viewer) };
        await controller.Get();
        Assert.That(note.Body.Contains("7/10"), Is.EqualTo(!hidden));
        Assert.That(note.Body.Contains("| Код | 7 |"), Is.EqualTo(!hidden));
    }

    [TestCase("student", false, false)]
    [TestCase("mentor", false, false)]
    [TestCase("other-course-teacher", true, false)]
    [TestCase("student", false, true)]
    public async Task DirectSolutionEndpointCannotBypassPolicy(string viewer, bool forbidden, bool taskFilteredOut)
    {
        var course = Course(true);
        if (taskFilteredOut) course.Homeworks = Array.Empty<HomeworkViewModel>();
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(course);
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(c => c.GetSolutionById(4)).ReturnsAsync(new SolutionDto
        {
            Id = 4, TaskId = 3, StudentId = "student", Rating = 7, State = SolutionState.Rated
        });
        var controller = new SolutionsController(solutions.Object, Mock.Of<IAuthServiceClient>(), courses.Object)
        {
            ControllerContext = Viewer(viewer)
        };
        var result = await controller.GetSolutionById(4);
        if (forbidden) Assert.That(result, Is.TypeOf<ForbidResult>());
        else
        {
            var returned = (SolutionDto)((OkObjectResult)result).Value;
            Assert.That(returned.Rating, Is.EqualTo(viewer == "mentor" ? (int?)7 : null));
        }
    }
}

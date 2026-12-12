using System;
using System.Collections.Generic;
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
            Id = 2,
            Tags = hide ? new List<string> { HomeworkTags.HideRatings } : new List<string>(),
            Tasks = new List<HomeworkTaskViewModel> { new HomeworkTaskViewModel { Id = 3, MaxRating = 10 } }
        } }
    };

    [TestCase("student", true, true)]
    [TestCase("student", false, false)]
    [TestCase("mentor", true, false)]
    [TestCase("other-course-teacher", true, true)]
    public void PolicyDependsOnHomeworkAndCourseMembership(string viewer, bool setting, bool hidden)
    {
        Assert.That(GradeVisibility.HiddenTaskIds(Course(setting), viewer).Contains(3), Is.EqualTo(hidden));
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
        GradeVisibility.Apply(solution, GradeVisibility.HiddenTaskIds(Course(true), "student"));
        var response = new GetSolutionModel(solution, null, null);
        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        Assert.That(document.RootElement.GetProperty("rating").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(response.IsRatingHidden, Is.True);
        Assert.That(document.RootElement.TryGetProperty("requiresRevision", out _), Is.False);
        Assert.That(response.State, Is.EqualTo(expected));
        Assert.That(response.LecturerComment, Is.EqualTo("Исправьте обработку ошибок."));
    }

    [Test]
    public void NestedStatisticsRedactsAllAttemptsOfHiddenTaskOnly()
    {
        var hidden = new SolutionDto { TaskId = 3, Rating = 8 };
        var visible = new SolutionDto { TaskId = 9, Rating = 6 };
        var rows = new[] { new StudentSolutionsTableDto { Homeworks = new List<StudentSolutionsTableHomeworkDto>
        {
            new StudentSolutionsTableHomeworkDto { Tasks = new List<StudentSolutionsTableTaskDto>
            {
                new StudentSolutionsTableTaskDto { Solutions = new List<SolutionDto> { hidden, visible } }
            } }
        } } };
        GradeVisibility.Apply(rows, new HashSet<long> { 3 });
        Assert.That(hidden.Rating, Is.Null);
        Assert.That(visible.Rating, Is.EqualTo(6));
    }

    [TestCase("student", true)]
    [TestCase("mentor", false)]
    public async Task StatisticsAndChartsApplyTheSamePrivacyRule(string viewer, bool hidden)
    {
        var course = Course(true);
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseById(1)).ReturnsAsync(course);
        courses.Setup(c => c.GetMentorsToAssignedStudents(1)).ReturnsAsync(Array.Empty<MentorToAssignedStudentsDTO>());
        var auth = new Mock<IAuthServiceClient>();
        auth.Setup(a => a.GetAccountsData(It.IsAny<string[]>())).ReturnsAsync(new[] { new AccountDataDto("student", "Test", "Student", "student@example.test", "Student", false) });
        var rows = new[] { new StudentSolutionsTableDto { StudentId = "student",
            Homeworks = new List<StudentSolutionsTableHomeworkDto> { new StudentSolutionsTableHomeworkDto
            {
                Id = 2, Tasks = new List<StudentSolutionsTableTaskDto> { new StudentSolutionsTableTaskDto
                {
                    Id = 3, Solutions = new List<SolutionDto> { new SolutionDto { Id = 4, TaskId = 3, Rating = 8 } }
                } }
            } }
        } };
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetCourseStatistics(1, viewer)).ReturnsAsync(rows);
        solutions.Setup(s => s.GetBenchmarkStatistics(1)).ReturnsAsync(new StatisticsCourseStudentsBenchmarkDTO
        {
            AverageStudentSolutions = new[] { new StatisticsCourseMeasureSolutionModel { TaskId = 3, Rating = 8 } },
            BestStudentSolutions = new[] { new StatisticsCourseMeasureSolutionModel { TaskId = 3, Rating = 10 } }
        });
        var controller = new StatisticsController(solutions.Object, auth.Object, courses.Object) { ControllerContext = Viewer(viewer) };
        var statsResult = await controller.GetCourseStatistics(1);
        Assert.That(statsResult, Is.TypeOf<OkObjectResult>());
        Assert.That(rows[0].Homeworks[0].Tasks[0].Solutions[0].Rating, Is.EqualTo(hidden ? null : (int?)8));
        var chartResult = (OkObjectResult)await controller.GetChartStatistics(1);
        var chart = (AdvancedCourseStatisticsViewModel)chartResult.Value;
        Assert.That(chart.AverageStudentSolutions.Length, Is.EqualTo(hidden ? 0 : 1));
        Assert.That(chart.BestStudentSolutions.Length, Is.EqualTo(hidden ? 0 : 1));
        Assert.That(chart.HiddenTaskIds.Length, Is.EqualTo(hidden ? 1 : 0));
    }

    [TestCase("student", true)]
    [TestCase("mentor", false)]
    public async Task AchievementDoesNotDiscloseTheHiddenScore(string viewer, bool hidden)
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(Course(true));
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(s => s.GetTaskSolutionStatistics(1, 3)).ReturnsAsync(new[] { new StudentSolutionsDto
        {
            StudentId = "student", Solutions = new[] { new SolutionDto
            {
                Id = 4, TaskId = 3, StudentId = "student", Rating = 7, State = SolutionState.Rated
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
            new TaskDeadlineDto { TaskId = 3, Tags = new[] { HomeworkTags.BonusTask, HomeworkTags.HideRatings }, DeadlineDate = due },
            new TaskDeadlineDto { TaskId = 4, Tags = Array.Empty<string>(), DeadlineDate = due },
            new TaskDeadlineDto { TaskId = 5, Tags = new[] { HomeworkTags.HideRatings }, DeadlineDate = due },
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

        Assert.That(deadlines[0].Rating, Is.Null);
        Assert.That(deadlines[0].SolutionState, Is.EqualTo(SolutionState.Rated));
        Assert.That(deadlines[0].IsRatingHidden, Is.True);
        Assert.That(deadlines[1].Rating, Is.EqualTo(10));
        Assert.That(deadlines[1].SolutionState, Is.EqualTo(SolutionState.Final));
        Assert.That(deadlines[1].IsRatingHidden, Is.False);
        Assert.That(deadlines[2].SolutionState, Is.Null);
        Assert.That(deadlines[2].IsRatingHidden, Is.True);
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

    [TestCase("student", false)]
    [TestCase("mentor", false)]
    [TestCase("other-course-teacher", true)]
    public async Task DirectSolutionEndpointCannotBypassPolicy(string viewer, bool forbidden)
    {
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(Course(true));
        var solutions = new Mock<ISolutionsServiceClient>();
        solutions.Setup(c => c.GetSolutionById(4)).ReturnsAsync(new SolutionDto
        {
            Id = 4, TaskId = 3, StudentId = "student", Rating = 7, State = SolutionState.Rated
        });
        var controller = new SolutionsController(solutions.Object, Mock.Of<IAuthServiceClient>(), courses.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("_id", viewer) }, "test"))
            } }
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

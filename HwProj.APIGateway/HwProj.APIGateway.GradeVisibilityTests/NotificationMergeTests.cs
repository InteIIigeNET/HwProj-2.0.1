using System;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using HwProj.Models.CoursesService;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.Models.AuthService.DTO;
using HwProj.AuthService.Client;
using HwProj.CoursesService.Client;
using HwProj.Models.NotificationsService;
using HwProj.NotificationsService.Client;
using HwProj.APIGateway.API.Controllers;
using HwProj.Models.SolutionsService;
using HwProj.NotificationService.Events.SolutionsService;
using HwProj.NotificationsService.API.EventHandlers;
using HwProj.NotificationsService.API.Models;
using HwProj.NotificationsService.API.Repositories;
using HwProj.NotificationsService.API.Services.Digest;
using HwProj.NotificationsService.API.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using CategoryState = HwProj.NotificationsService.API.Models.CategoryState;

namespace HwProj.APIGateway.GradeVisibilityTests;

public class NotificationMergeTests
{
    private sealed class CourseResponse : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Respond(request));
    }

    [TestCase(true, "student", true)]
    [TestCase(false, "student", false)]
    [TestCase(true, "mentor", false)]
    [TestCase(true, "student", true, true)]
    [TestCase(false, "student", false, true)]
    [TestCase(false, "student", true, true, true)]
    [TestCase(false, "mentor", true, true, false, 4)]
    public async Task DigestRechecksVisibilityAfterNotificationWasCreated(bool hide, string recipient, bool expectedHidden,
        bool scheduled = false, bool unavailable = false, int courseTaskId = 3)
    {
        var original = new DigestItem
        {
            Kind = DigestItemKind.SolutionRated, CourseId = 1, TaskId = 3,
            TaskTitle = "Task", Rating = 7, MaxRating = 10, PreviousRating = 5,
            Comment = "Improve naming\n| Критерий оценивания | Баллы |\n| --- | --- |\n| Code | 7 |"
        };
        var repository = new Mock<INotificationsRepository>();
        repository.Setup(r => r.GetDigestNotificationsAsync(It.IsAny<string[]>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new[] { original.ToDigestOnlyNotification(recipient, "SolutionService", CategoryState.Homeworks) });
        repository.Setup(r => r.GetDigestRecipientIdsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(new[] { recipient });
        var course = new CourseDTO
        {
            Id = 1, MentorIds = new[] { "mentor" }, CourseMates = Array.Empty<CourseMateViewModel>(),
            Homeworks = new[]
            {
                new HomeworkViewModel { Tasks = null },
                new HomeworkViewModel
                {
                    Tags = hide ? new List<string> { HomeworkTags.HideRatings } : new List<string>(),
                    Tasks = { new HomeworkTaskViewModel { Id = courseTaskId } }
                }
            }
        };
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new CourseResponse
        {
            Respond = request =>
            {
                Assert.That(request.RequestUri.AbsolutePath, Is.EqualTo("/api/Courses/1"));
                Assert.That(request.Headers.GetValues("UserId").Single(), Is.EqualTo(recipient));
                return unavailable ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage { Content = JsonContent.Create(course) };
            }
        }));
        var auth = new Mock<IAuthServiceClient>();
        var account = new AccountDataDto(recipient, "Test", "User", "user@example.test", "Student", false);
        auth.Setup(a => a.GetAccountData(recipient)).ReturnsAsync(account);
        auth.Setup(a => a.GetAccountsData(It.IsAny<string[]>())).ReturnsAsync(new[] { account });
        IReadOnlyList<DigestEmail> sent = null;
        var email = new Mock<IEmailService>();
        email.Setup(e => e.SendDigestsAsync(It.IsAny<IReadOnlyList<DigestEmail>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DigestEmail>, CancellationToken>((messages, _) => sent = messages)
            .ReturnsAsync((IReadOnlyList<DigestEmail> messages, CancellationToken _) => messages);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            { ["Services:Courses"] = "https://courses.example.test", ["Notification:Url"] = "https://example.test" }).Build();
        var service = new DigestService(repository.Object, auth.Object, clients.Object, email.Object, cache,
            Options.Create(new DigestOptions()), config, NullLogger<DigestService>.Instance);

        if (scheduled)
            await service.SendDigestsAsync(DateTime.UtcNow, CancellationToken.None);
        else
            Assert.That((await service.SendRequestedDigestAsync(recipient)).Succeeded, Is.True);

        clients.Verify(f => f.CreateClient(It.IsAny<string>()), Times.Once);
        var entry = sent.Single().Message.Sections.Single().Groups.Single().Entries.Single();
        Assert.That(entry.Badge, Is.EqualTo(expectedHidden ? "Проверено" : "7 / 10"));
        Assert.That(entry.Criteria.Count, Is.EqualTo(expectedHidden ? 0 : 1));
        Assert.That(entry.Quote, Is.EqualTo("Improve naming"));
        var message = sent.Single().Message;
        foreach (var body in new[] { DigestTemplate.RenderText(message, "Test", "https://example.test"),
                     DigestTemplate.RenderHtml(message, "Test", "https://example.test", "cid:logo") })
        {
            Assert.That(body, Does.Contain("Improve naming"));
            Assert.That(body.Contains("7 / 10"), Is.EqualTo(!expectedHidden));
            Assert.That(body.Contains("было 5"), Is.EqualTo(!expectedHidden));
            Assert.That(body.Contains("Code"), Is.EqualTo(!expectedHidden));
        }
    }

    private static async Task<Notification> SaveRatingNotification(string[] tags, SolutionState state, int? rating, int? previous)
    {
        Notification saved = null;
        var repository = new Mock<INotificationsRepository>();
        repository.Setup(r => r.AddAsync(It.IsAny<Notification>()))
            .Callback<Notification>(n => saved = n).ReturnsAsync(1);
        var handler = new RateEventHandler(repository.Object, new ConfigurationBuilder().Build());
        await handler.HandleAsync(new RateEvent(
            new HomeworkTaskViewModel
            {
                Id = 3, Title = "Task", MaxRating = 10, Tags = tags
            },
            new SolutionViewModel
            {
                StudentId = "student", Rating = rating, State = state,
                LecturerComment = "Improve naming\n| Критерий оценивания | Баллы |\n| --- | --- |\n| Code | 7 |"
            }, 1, "Course", previous));

        Assert.That(saved, Is.Not.Null);
        return saved;
    }

    [TestCase(null, true)]
    [TestCase(7, false)]
    public async Task MissingRatingOrTagsLeavesOnlyStatusAndComment(int? rating, bool hasTags)
    {
        var saved = await SaveRatingNotification(hasTags ? Array.Empty<string>() : null, SolutionState.Rated, rating, 5);
        Assert.That(saved.Body, Does.Contain("Проверено").And.Contain("Improve naming"));
        Assert.That(saved.Body, Does.Not.Contain("/ 10").And.Not.Contain("Code"));
        Assert.That(saved.DigestData, Does.Not.Contain("Rating").And.Not.Contain("Code"));
    }

    [TestCase(0, false, SolutionState.Rated, "0 / 10")]
    [TestCase(10, true, SolutionState.Final, "Проверено")]
    public async Task DigestDistinguishesVisibleZeroFromHiddenMaximum(int rating, bool hidden, SolutionState state,
        string expectedBadge)
    {
        var tags = hidden ? new[] { HomeworkTags.HideRatings } : Array.Empty<string>();
        var saved = await SaveRatingNotification(tags, state, rating, null);
        var item = DigestItem.FromNotification(saved);
        Assert.That(item.State, Is.EqualTo(SolutionState.Rated));
        Assert.That(item.Rating, Is.EqualTo(hidden ? null : (int?)rating));
        Assert.That(saved.Body, Does.Contain(expectedBadge));
        var entry = DigestBuilder.Build(new[] { item }, DateTime.UtcNow, "https://example.test")
            .Sections.Single().Groups.Single().Entries.Single();
        Assert.That(entry.Badge, Is.EqualTo(expectedBadge));
    }

    [TestCase(true, false, null)]
    [TestCase(true, true, null)]
    [TestCase(false, false, null)]
    [TestCase(true, false, 5)]
    [TestCase(true, true, 5)]
    [TestCase(false, false, 5)]
    public async Task NotificationAndDigestRespectHiddenScores(bool hidden, bool revision, int? previous)
    {
        var tags = hidden ? new[] { HomeworkTags.HideRatings } : Array.Empty<string>();
        var state = revision ? SolutionState.RequiresRevision : SolutionState.Rated;
        var saved = await SaveRatingNotification(tags, state, 7, previous);
        Assert.That(saved.Body.Contains("7 / 10"), Is.EqualTo(!hidden));
        Assert.That(saved.Body.Contains("5 / 10"), Is.EqualTo(!hidden && previous.HasValue));
        Assert.That(saved.Body.Contains("Improve naming"), Is.True);
        var item = DigestItem.FromNotification(saved);
        Assert.That(item.Rating, Is.EqualTo(hidden ? null : (int?)7));
        Assert.That(item.PreviousRating, Is.EqualTo(hidden ? null : previous));
        Assert.That(item.MaxRating, Is.EqualTo(hidden ? null : (int?)10));
        Assert.That(item.State, Is.EqualTo(state));
        Assert.That(saved.DigestData, Does.Not.Contain("IsRatingHidden").And.Not.Contain("RequiresRevision"));
        Assert.That(item.Comment.Contains("| Code | 7 |"), Is.EqualTo(!hidden));
        var entry = DigestBuilder.Build(new[] { item }, DateTime.UtcNow, "https://example.test")
            .Sections.Single().Groups.Single().Entries.Single();
        Assert.That(entry.Badge, Is.EqualTo(hidden
            ? revision ? "Требуется исправить" : "Проверено"
            : "7 / 10"));
        Assert.That(entry.Criteria.Count, Is.EqualTo(hidden ? 0 : 1));
        if (hidden) Assert.That(entry.Hint, Is.Null);

        // Открытую в момент проверки оценку преподаватель скрыл до чтения ленты.
        var note = new NotificationViewModel { Body = saved.Body, Sender = saved.Sender };
        var notifications = new Mock<INotificationsServiceClient>();
        notifications.Setup(n => n.Get(It.IsAny<string>())).ReturnsAsync(new[] { new CategorizedNotifications
        {
            SeenNotifications = Array.Empty<NotificationViewModel>(), NotSeenNotifications = new[] { note }
        } });
        var courses = new Mock<ICoursesServiceClient>();
        courses.Setup(c => c.GetCourseByTask(3)).ReturnsAsync(new CourseDTO
        {
            MentorIds = Array.Empty<string>(), Homeworks = new[] { new HomeworkViewModel
            {
                Tags = { HomeworkTags.HideRatings }, Tasks = { new HomeworkTaskViewModel { Id = 3 } }
            } }
        });
        var controller = new NotificationsController(notifications.Object, courses.Object)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        await controller.Get();
        Assert.That(note.Body, Does.Contain(revision ? "Требуется исправить" : "Проверено"));
        Assert.That(note.Body, Does.Contain("Improve naming").And.Contain("taskId=3"));
        Assert.That(note.Body, Does.Not.Contain("7 / 10").And.Not.Contain("5 / 10").And.Not.Contain("Code"));
        courses.Verify(c => c.GetCourseByTask(3), hidden ? Times.Never() : Times.Once());
    }
}

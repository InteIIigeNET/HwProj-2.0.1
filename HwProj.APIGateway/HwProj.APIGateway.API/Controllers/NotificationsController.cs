using System;
using System.Net;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HwProj.CoursesService.Client;
using HwProj.APIGateway.API.Services;
using HwProj.Models.NotificationsService;
using HwProj.Models.Result;
using HwProj.Models.Roles;
using HwProj.NotificationsService.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HwProj.APIGateway.API.Controllers;

[Route("api/[controller]")]
[Authorize]
[ApiController]
public class NotificationsController : AggregationController
{
    private readonly INotificationsServiceClient _notificationsClient;
    private readonly ICoursesServiceClient _coursesClient;

    public NotificationsController(INotificationsServiceClient notificationsClient, ICoursesServiceClient coursesClient) : base(null)
    {
        _notificationsClient = notificationsClient;
        _coursesClient = coursesClient;
    }

    [HttpGet("getNewNotificationsCount")]
    public async Task<int> GetNewNotificationsCount()
    {
        var count = await _notificationsClient.GetNewNotificationsCount(UserId);
        return count;
    }

    [HttpGet("get")]
    [ProducesResponseType(typeof(CategorizedNotifications[]), (int)HttpStatusCode.OK)]
    public async Task<IActionResult> Get()
    {
        var result = await _notificationsClient.Get(UserId);
        var hiddenTasks = new Dictionary<long, bool>();
        foreach (var notification in result.SelectMany(c => c.SeenNotifications.Concat(c.NotSeenNotifications)))
        {
            var body = notification.Body ?? "";
            if (notification.Sender != "SolutionService") continue;
            var legacy = body.StartsWith("Задача ", StringComparison.Ordinal) && body.Contains("оценена на");
            if (!legacy && !body.StartsWith("<b>Решение проверено</b>", StringComparison.Ordinal) &&
                !body.StartsWith("<b>Оценка обновлена</b>", StringComparison.Ordinal)) continue;

            var endOfLink = body.IndexOf("</a>", StringComparison.Ordinal);
            var match = Regex.Match(body, @"taskId=(\d+)");
            if (endOfLink < 0 || match.Index >= endOfLink || !long.TryParse(match.Groups[1].Value, out var taskId))
            {
                notification.Body = "Решение проверено. Результат доступен на странице решения.";
                continue;
            }

            // Обработчик уже заменил оценку статусом. Сохраняем его вместе с комментарием.
            var details = body[(endOfLink + 4)..];
            if (!legacy && Regex.IsMatch(details, @"^\.?<br/><span[^>]*>Статус: ")) continue;

            // Баллы могли быть открыты в момент проверки и скрыты позднее.
            if (!hiddenTasks.TryGetValue(taskId, out var hidden))
            {
                var course = await _coursesClient.GetCourseByTask(taskId);
                hidden = course == null || GradeVisibility.IsHidden(course, UserId, taskId) ||
                         !course.Homeworks.Any(h => h.Tasks.Any(t => t.Id == taskId));
                hiddenTasks[taskId] = hidden;
            }
            if (hidden)
            {
                var quote = legacy ? -1 : details.IndexOf("<div ", StringComparison.Ordinal);
                notification.Body = body[..(endOfLink + 4)] + (legacy ? " проверена." : ".") +
                                    "<br/>Статус: Проверено" + (quote < 0 ? "" : details[quote..]);
            }
        }
        return Ok(result);
    }

    [HttpPut("markAsSeen")]
    public async Task<IActionResult> MarkAsSeen([FromBody] long[] notificationIds)
    {
        await _notificationsClient.MarkAsSeen(UserId, notificationIds);
        return Ok();
    }

    [HttpGet("settings")]
    [Authorize]
    [ProducesResponseType(typeof(NotificationsSettingDto[]), (int)HttpStatusCode.OK)]
    public async Task<IActionResult> GetSettings()
    {
        var isLecturer = User.IsInRole(Roles.LecturerRole);
        if (!isLecturer) return Ok(Array.Empty<NotificationsSettingDto>());

        var settings = await _notificationsClient.GetSettings(UserId);
        return Ok(settings);
    }

    [HttpPut("settings")]
    [Authorize]
    public async Task<IActionResult> ChangeSetting(NotificationsSettingDto newSetting)
    {
        await _notificationsClient.ChangeSetting(UserId, newSetting);
        return Ok();
    }

    [HttpPost("digest")]
    [ProducesResponseType(typeof(Result), (int)HttpStatusCode.OK)]
    public async Task<IActionResult> SendDigest()
    {
        var result = await _notificationsClient.SendDigest(UserId);
        return Ok(result);
    }
}

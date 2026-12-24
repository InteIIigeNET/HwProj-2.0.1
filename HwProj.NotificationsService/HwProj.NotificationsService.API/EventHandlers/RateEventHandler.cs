using System;
using System.Linq;
using System.Threading.Tasks;
using HwProj.EventBus.Client.Interfaces;
using HwProj.NotificationService.Events.SolutionsService;
using HwProj.Models.CoursesService;
using HwProj.NotificationsService.API.Models;
using HwProj.NotificationsService.API.Repositories;
using HwProj.NotificationsService.API.Services.Digest;
using HwProj.NotificationsService.API.Services.Messages;
using Microsoft.Extensions.Configuration;

namespace HwProj.NotificationsService.API.EventHandlers
{
    public class RateEventHandler : IEventHandler<RateEvent>
    {
        private readonly INotificationsRepository _notificationRepository;
        private readonly IConfigurationSection _configuration;

        public RateEventHandler(
            INotificationsRepository notificationRepository,
            IConfiguration configuration)
        {
            _notificationRepository = notificationRepository;
            _configuration = configuration.GetSection("Notification");
        }

        public async Task HandleAsync(RateEvent @event)
        {
            var taskUrl = $"{_configuration["Url"]}/courses/{@event.CourseId}/homeworks?taskId={@event.Task.Id}";
            var item = new DigestItem
            {
                Kind = DigestItemKind.SolutionRated,
                CourseId = @event.CourseId,
                CourseName = @event.CourseName,
                TaskId = @event.Task.Id,
                TaskTitle = @event.Task.Title,
                Rating = @event.Solution.Rating,
                MaxRating = @event.Task.MaxRating,
                PreviousRating = @event.PreviousRating,
                State = @event.Solution.State,
                Comment = @event.Solution.LecturerComment
            };
            if (item.Rating == null || @event.Task.Tags == null || @event.Task.Tags.Contains(HomeworkTags.HideRatings))
                item.HideRating();

            var comment = LecturerComment.Parse(item.Comment);
            var isUpdate = @event.PreviousRating != null;
            var taskLink = NotificationHtml.Link(taskUrl, @event.Task.Title);

            var message = new NotificationMessage(CategoryState.Homeworks,
                    isUpdate ? "Оценка обновлена" : "Решение проверено")
                .WithSubject(isUpdate
                    ? $"Обновлена оценка за задачу «{@event.Task.Title}»"
                    : $"Оценка за задачу «{@event.Task.Title}»")
                .WithText(isUpdate
                    ? $"Преподаватель обновил проверку вашего решения задачи {taskLink}."
                    : $"Преподаватель проверил ваше решение задачи {taskLink}.");
            if (item.Rating is { } rating)
            {
                message.WithDetail("Оценка", NotificationHtml.Bold($"{rating} / {item.MaxRating}"));
                if (item.PreviousRating is { } previous && previous != rating)
                    message.WithDetail("Было", NotificationHtml.Encode($"{previous} / {item.MaxRating}"));
            }
            else
                message.WithDetail("Статус", item.ReviewLabel());

            message
                .WithBreakdown("Критерии оценивания", comment.Criteria)
                .WithQuote("Комментарий преподавателя", comment.Text)
                .WithAction("Открыть задачу", taskUrl)
                .WithDigest(item);

            var notification = message.ToNotification(@event.Solution.StudentId, "SolutionService",
                @event.Solution.RatingDate ?? DateTime.UtcNow);
            await _notificationRepository.AddAsync(notification);
        }
    }
}

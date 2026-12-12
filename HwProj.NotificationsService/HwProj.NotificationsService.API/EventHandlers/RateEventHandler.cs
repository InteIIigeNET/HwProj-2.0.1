using System;
using System.Linq;
using System.Threading.Tasks;
using HwProj.EventBus.Client.Interfaces;
using HwProj.NotificationService.Events.SolutionsService;
using HwProj.Models.CoursesService;
using HwProj.Models.SolutionsService;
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
            var hidden = @event.Task.Tags?.Contains(HomeworkTags.HideRatings) == true;
            var requiresRevision = @event.Solution.State == SolutionState.RequiresRevision;
            var commentText = hidden
                ? SolutionCommentUtils.WithoutCriterionScores(@event.Solution.LecturerComment)
                : @event.Solution.LecturerComment;
            var comment = LecturerComment.Parse(commentText);
            var rating = @event.Solution.Rating ?? 0;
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
            if (hidden)
                message.WithDetail("Статус", requiresRevision ? "Требуется исправить" : "Проверено");
            else
                message.WithDetail("Оценка", NotificationHtml.Bold($"{rating} / {@event.Task.MaxRating}"));
            if (!hidden && isUpdate && @event.PreviousRating != rating)
                message.WithDetail("Было", NotificationHtml.Encode($"{@event.PreviousRating} / {@event.Task.MaxRating}"));

            message
                .WithBreakdown("Критерии оценивания", comment.Criteria)
                .WithQuote("Комментарий преподавателя", comment.Text)
                .WithAction("Открыть задачу", taskUrl)
                .WithDigest(new DigestItem
                {
                    Kind = DigestItemKind.SolutionRated,
                    CourseId = @event.CourseId,
                    CourseName = @event.CourseName,
                    TaskId = @event.Task.Id,
                    TaskTitle = @event.Task.Title,
                    Rating = hidden ? (int?)null : rating,
                    MaxRating = hidden ? (int?)null : @event.Task.MaxRating,
                    PreviousRating = hidden ? null : @event.PreviousRating,
                    IsRatingHidden = hidden,
                    RequiresRevision = requiresRevision,
                    Comment = commentText
                });

            var notification = message.ToNotification(@event.Solution.StudentId, "SolutionService",
                @event.Solution.RatingDate ?? DateTime.UtcNow);
            await _notificationRepository.AddAsync(notification);
        }
    }
}

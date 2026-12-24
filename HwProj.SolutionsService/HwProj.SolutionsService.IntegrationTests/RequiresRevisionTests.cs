using System;
using System.Threading.Tasks;
using AutoMapper;
using HwProj.AuthService.Client;
using HwProj.CoursesService.Client;
using HwProj.EventBus.Client.Interfaces;
using HwProj.Models.CoursesService;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.Models.SolutionsService;
using HwProj.NotificationService.Events.SolutionsService;
using HwProj.SolutionsService.API;
using HwProj.SolutionsService.API.Models;
using HwProj.SolutionsService.API.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using SolutionRatingService = HwProj.SolutionsService.API.Services.SolutionsService;

namespace HwProj.SolutionsService.IntegrationTests
{
    [TestFixture]
    public class RequiresRevisionTests
    {
        [TestCase(SolutionState.Rated, 1)]
        [TestCase(SolutionState.RequiresRevision, 3)]
        public void StateSurvivesDtoAndGatewayResponse(SolutionState state, int expectedValue)
        {
            var mapper = new MapperConfiguration(c => c.AddProfile<AutomapperProfile>()).CreateMapper();
            var entity = new Solution
            {
                Id = 42, Rating = 7, State = state
            };

            // Solutions Service использует AutoMapper для списков и статистики.
            var dto = mapper.Map<SolutionDto>(entity);
            Assert.That(dto.State, Is.EqualTo(state));

            // Отдельное решение возвращается как Solution, а клиент Gateway читает SolutionDto.
            var received = JsonConvert.DeserializeObject<SolutionDto>(JsonConvert.SerializeObject(entity))
                ?? throw new InvalidOperationException("Solution response was not deserialized");
            Assert.That(received.State, Is.EqualTo(state));
            var response = new GetSolutionModel(received, null, null);
            var json = JObject.Parse(JsonConvert.SerializeObject(response, new JsonSerializerSettings
            {
                ContractResolver = new CamelCasePropertyNamesContractResolver()
            }));
            Assert.That(json["requiresRevision"], Is.Null);
            Assert.That(json.Value<int>("state"), Is.EqualTo(expectedValue));
            Assert.That(json.Value<int>("rating"), Is.EqualTo(7));
        }

        [TestCase(true, SolutionState.RequiresRevision, 7, SolutionState.RequiresRevision)]
        [TestCase(true, SolutionState.RequiresRevision, 10, SolutionState.RequiresRevision)]
        [TestCase(true, SolutionState.Rated, 10, SolutionState.Final)]
        [TestCase(true, SolutionState.Rated, 0, SolutionState.Rated)]
        [TestCase(false, SolutionState.RequiresRevision, 7, SolutionState.Rated)]
        [TestCase(true, SolutionState.Final, 7, SolutionState.Rated)]
        public async Task RatingSavesTheSameStateInRepositoryAndEvent(bool hidden, SolutionState requested,
            int rating, SolutionState expectedState)
        {
            var repository = new Mock<ISolutionsRepository>();
            repository.Setup(r => r.GetAsync(42)).ReturnsAsync(new Solution
            {
                Id = 42, TaskId = 5, State = SolutionState.RequiresRevision
            });
            var courses = new Mock<ICoursesServiceClient>();
            courses.Setup(c => c.GetTask(5, false)).ReturnsAsync(new HomeworkTaskViewModel
            {
                MaxRating = 10, Tags = hidden ? new[] { HomeworkTags.HideRatings } : Array.Empty<string>()
            });
            var events = new Mock<IEventBus>();
            var mapper = new MapperConfiguration(c => c.AddProfile<AutomapperProfile>()).CreateMapper();
            var service = new SolutionRatingService(repository.Object, events.Object, mapper, courses.Object,
                Mock.Of<IAuthServiceClient>(), Mock.Of<IGithubSolutionCommitsRepository>(),
                Mock.Of<IConfiguration>());

            await service.RateSolutionAsync(42, "lecturer", rating, "comment", requested);

            repository.Verify(r => r.RateSolutionAsync(42, expectedState, "lecturer", rating,
                It.IsAny<DateTime>(), "comment"), Times.Once);
            events.Verify(e => e.Publish(It.Is<RateEvent>(value =>
                value.Solution.State == expectedState && value.Solution.Rating == rating)), Times.Once);
        }

        [Test]
        public void EmptySolutionMappingPreservesRequestedState()
        {
            var mapper = new MapperConfiguration(c => c.AddProfile<AutomapperProfile>()).CreateMapper();
            var solution = mapper.Map<Solution>(new SolutionViewModel { State = SolutionState.RequiresRevision });
            Assert.That(solution.State, Is.EqualTo(SolutionState.RequiresRevision));
        }

        [Test, Category("LocalDatabase"), Explicit("Требуется локальная база SolutionsServiceDB")]
        public async Task RepositoryCanChangeRevisionStateWithoutChangingOtherSolutionData()
        {
            var options = new DbContextOptionsBuilder<SolutionContext>().UseSqlServer(
                "Server=(localdb)\\mssqllocaldb;Database=SolutionsServiceDB;Trusted_Connection=True;").Options;
            using (var context = new SolutionContext(options))
            using (var transaction = await context.Database.BeginTransactionAsync())
            {
                // Все изменения теста откатываются, реальные решения не обновляются.
                var repository = new SolutionsRepository(context);
                var id = await repository.AddAsync(new Solution
                {
                    TaskId = 0, StudentId = "revision-persistence-test", Comment = "original submission",
                    PublicationDate = DateTime.UtcNow, State = SolutionState.Posted
                });
                foreach (var state in new[] { SolutionState.RequiresRevision, SolutionState.Rated })
                {
                    await repository.RateSolutionAsync(id, state, "test-lecturer", 7,
                        DateTime.UtcNow, "teacher comment");
                    var saved = await context.Solutions.AsNoTracking().SingleAsync(s => s.Id == id);
                    Assert.That(saved.State, Is.EqualTo(state));
                    Assert.That(saved.Rating, Is.EqualTo(7));
                    Assert.That(saved.Comment, Is.EqualTo("original submission"));
                    Assert.That(saved.LecturerComment, Is.EqualTo("teacher comment"));
                }
                transaction.Rollback();
            }
        }
    }
}

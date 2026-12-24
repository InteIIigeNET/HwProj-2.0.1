using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using HwProj.AuthService.Client;
using HwProj.CoursesService.Client;
using HwProj.EventBus.Client.Interfaces;
using HwProj.Models.AuthService.DTO;
using HwProj.Models.CoursesService;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.Models.SolutionsService;
using HwProj.Models.StatisticsService;
using HwProj.NotificationService.Events.SolutionsService;
using HwProj.SolutionsService.API.Domains;
using HwProj.SolutionsService.API.Models;
using HwProj.SolutionsService.API.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Octokit;

namespace HwProj.SolutionsService.API.Services
{
    public class SolutionsService : ISolutionsService
    {
        private readonly ISolutionsRepository _solutionsRepository;
        private readonly IEventBus _eventBus;
        private readonly IMapper _mapper;
        private readonly ICoursesServiceClient _coursesServiceClient;
        private readonly IAuthServiceClient _authServiceClient;
        private readonly IGithubSolutionCommitsRepository _githubSolutionCommitsRepository;
        private readonly IConfiguration _configuration;

        public SolutionsService(
            ISolutionsRepository solutionsRepository,
            IEventBus eventBus,
            IMapper mapper,
            ICoursesServiceClient coursesServiceClient,
            IAuthServiceClient authServiceClient,
            IGithubSolutionCommitsRepository githubSolutionCommitsRepository,
            IConfiguration configuration)
        {
            _solutionsRepository = solutionsRepository;
            _eventBus = eventBus;
            _mapper = mapper;
            _coursesServiceClient = coursesServiceClient;
            _authServiceClient = authServiceClient;
            _githubSolutionCommitsRepository = githubSolutionCommitsRepository;
            _configuration = configuration;
        }

        public async Task<Solution[]> GetAllSolutionsAsync()
        {
            return await _solutionsRepository.GetAll().ToArrayAsync();
        }

        public Task<Solution> GetSolutionAsync(long solutionId)
        {
            return _solutionsRepository.GetAsync(solutionId);
        }

        public async Task<Solution[]> GetTaskSolutionsFromStudentAsync(long taskId, string studentId)
        {
            var groups = await _coursesServiceClient.GetGroupsByTask(taskId);

            var studentGroupsIds = groups
                .Where(g => g.StudentsIds.Contains(studentId))
                .Select(g => g.Id);

            return await _solutionsRepository
                .FindAll(solution => solution.TaskId == taskId &&
                                     (solution.StudentId == studentId ||
                                      studentGroupsIds.Contains(solution.GroupId ?? 0)))
                .OrderBy(t => t.PublicationDate)
                .ToArrayAsync();
        }

        public async Task<Solution?[]> GetLastTaskSolutions(long[] taskIds, string studentId)
        {
            var potentialSolutions = await _solutionsRepository
                .FindAll(s => taskIds.Contains(s.TaskId))
                .Where(s => s.StudentId == studentId || s.GroupId != null)
                .ToArrayAsync();

            var groupIds = potentialSolutions
                .Where(s => s is { GroupId: { } })
                .Select(s => s!.GroupId!.Value)
                .Distinct()
                .ToArray();

            var groups = await _coursesServiceClient.GetGroupsById(groupIds);
            var studentGroups = groups
                .Where(x => x.StudentsIds.Contains(studentId))
                .Select(t => t.Id)
                .ToList();

            var solutions = potentialSolutions
                .Where(t => t.GroupId == null || studentGroups.Contains(t.GroupId.Value))
                .GroupBy(t => t.TaskId)
                .Select(t => t.OrderByDescending(s => s.PublicationDate).FirstOrDefault())
                .ToList();

            return taskIds.Select(t => solutions.FirstOrDefault(s => s?.TaskId == t)).ToArray();
        }

        public async Task<long> PostOrUpdateAsync(long taskId, Solution solution, HomeworkTaskViewModel task)
        {
            solution.PublicationDate = DateTime.UtcNow;
            solution.TaskId = taskId;

            var lastSolution =
                await _solutionsRepository
                    .FindAll(s => s.TaskId == taskId && s.StudentId == solution.StudentId)
                    .OrderByDescending(t => t.PublicationDate)
                    .FirstOrDefaultAsync();

            long? solutionId;

            if (lastSolution != null && lastSolution.State == SolutionState.Posted)
            {
                var isModified = lastSolution.GithubUrl != solution.GithubUrl || lastSolution.Comment != solution.Comment;
                await _solutionsRepository.UpdateAsync(lastSolution.Id, x => new Solution
                {
                    GithubUrl = solution.GithubUrl,
                    Comment = solution.Comment,
                    GroupId = solution.GroupId,
                    IsModified = isModified,
                    State = SolutionState.Posted,
                });
                solutionId = lastSolution.Id;
            }
            else
            {
                solutionId = await _solutionsRepository.AddAsync(solution);

                var solutionModel = _mapper.Map<SolutionViewModel>(solution);
                var courseSummary = await _coursesServiceClient.GetCourseSummaryByTask(solution.TaskId);
                var course = new CourseDTO
                {
                    Id = courseSummary.Id,
                    Name = courseSummary.Name,
                    MentorIds = courseSummary.MentorIds ?? Array.Empty<string>()
                };
                var student = await _authServiceClient.GetAccountData(solutionModel.StudentId);
                var studentModel = _mapper.Map<AccountDataDto>(student);
                _eventBus.Publish(new StudentPassTaskEvent(course, solutionModel, studentModel, task));
            }

            if (task.Tags.Contains(HomeworkTags.Test))
                await TrySaveSolutionCommitsInfo(solutionId.Value, solution.GithubUrl);
            return solutionId.Value;
        }

        public async Task PostEmptySolutionWithRateAsync(long taskId, Solution solution)
        {
            var hasSolution = await _solutionsRepository
                .FindAll(s => s.TaskId == taskId && s.StudentId == solution.StudentId)
                .AnyAsync();

            if (hasSolution) throw new InvalidOperationException("У студента имеются решения");
            var currentTime = DateTime.UtcNow;

            solution.PublicationDate = currentTime;
            solution.RatingDate = currentTime;
            solution.TaskId = taskId;
            solution.Id = await _solutionsRepository.AddAsync(solution);
            if (0 <= solution.Rating)
                await RateSolutionAsync(solution, solution.LecturerId!, solution.Rating, solution.LecturerComment, null);
        }

        public async Task RateSolutionAsync(long solutionId, string lecturerId, int newRating, string lecturerComment)
        {
            if (0 <= newRating)
            {
                var solution = await _solutionsRepository.GetAsync(solutionId);
                var previousRating = solution.State == SolutionState.Posted ? (int?)null : solution.Rating;
                await RateSolutionAsync(solution, lecturerId, newRating, lecturerComment, previousRating);
            }
        }

        private async Task RateSolutionAsync(Solution solution, string lecturerId, int newRating,
            string lecturerComment, int? previousRating)
        {
            var ratingDate = DateTime.UtcNow;
            var task = await _coursesServiceClient.GetTask(solution.TaskId);
            var courseSummary = await _coursesServiceClient.GetCourseSummaryByTask(solution.TaskId);
            var state = newRating >= task.MaxRating ? SolutionState.Final : SolutionState.Rated;
            await _solutionsRepository
                .RateSolutionAsync(solution.Id, state, lecturerId, newRating, ratingDate, lecturerComment);

            var solutionModel = _mapper.Map<SolutionViewModel>(solution);
            solutionModel.LecturerComment = lecturerComment;
            solutionModel.Rating = newRating;
            solutionModel.RatingDate = ratingDate;
            _eventBus.Publish(new RateEvent(task, solutionModel, courseSummary.Id, courseSummary.Name, previousRating));
        }

        public async Task DeleteSolutionAsync(long solutionId)
        {
            await _solutionsRepository.DeleteAsync(solutionId);
        }

        public async Task MarkSolutionFinal(long solutionId)
        {
            await _solutionsRepository.UpdateSolutionState(solutionId, SolutionState.Final);
        }

        public async Task<SolutionPreviewDto[]> GetAllUnratedSolutions(GetTasksSolutionsModel model)
        {
            var taskIds = model.TaskIds;
            var studentIds = model.StudentIds;

            if (taskIds.Length == 0 || studentIds?.Length == 0)
                return Array.Empty<SolutionPreviewDto>();

            var individualSolutions = GetIndividualSolutionsQuery(taskIds, studentIds);
            var (groupStudents, groupTaskIds) = await GetGroupStudentsAsync(taskIds, studentIds);

            if (groupStudents.Length == 0)
                return await GetUnratedSolutionsWithoutGroups(individualSolutions);

            return await GetGroupedUnratedSolutions(individualSolutions, groupStudents, groupTaskIds);
        }

        private IQueryable<Solution> GetIndividualSolutionsQuery(long[] taskIds, string[]? studentIds)
        {
            return studentIds == null
                ? _solutionsRepository.FindAll(s => taskIds.Contains(s.TaskId) && s.GroupId == null)
                : _solutionsRepository.FindAll(s => taskIds.Contains(s.TaskId) && s.GroupId == null &&
                                                    studentIds.Contains(s.StudentId));
        }

        private async Task<(GroupStudents[] Groups, long[] TaskIds)> GetGroupStudentsAsync(
            long[] taskIds, string[]? studentIds)
        {
            var groupPairs = await _solutionsRepository
                .FindAll(s => taskIds.Contains(s.TaskId) && s.GroupId != null)
                .Select(s => new { s.TaskId, GroupId = s.GroupId!.Value })
                .Distinct()
                .ToArrayAsync();

            var groups = groupPairs.Length == 0
                ? Array.Empty<GroupViewModel>()
                : await _coursesServiceClient.GetGroupsById(groupPairs.Select(p => p.GroupId).Distinct().ToArray())
                  ?? Array.Empty<GroupViewModel>();

            var groupStudents = groups
                .Select(g => new GroupStudents
                {
                    Id = g.Id,
                    StudentIds = (studentIds == null
                            ? g.StudentsIds
                            : g.StudentsIds.Where(studentIds.Contains))
                        .Distinct()
                        .ToArray()
                })
                .Where(g => g.StudentIds.Length > 0)
                .ToArray();

            var activeGroupIds = groupStudents.Select(g => g.Id).ToArray();
            var groupTaskIds = groupPairs
                .Where(p => activeGroupIds.Contains(p.GroupId))
                .Select(p => p.TaskId)
                .Distinct()
                .ToArray();

            return (groupStudents, groupTaskIds);
        }

        private async Task<SolutionPreviewDto[]> GetGroupedUnratedSolutions(
            IQueryable<Solution> individualSolutions,
            GroupStudents[] groupStudents,
            long[] groupTaskIds)
        {
            var activeGroupIds = groupStudents.Select(g => g.Id).ToArray();
            var groupLatest = await GetLatestGroupSolutionsAsync(groupTaskIds, activeGroupIds);

            var memberIds = groupStudents.SelectMany(g => g.StudentIds).Distinct().ToArray();
            var individualLatest = await GetLatestIndividualSolutionsAsync(groupTaskIds, memberIds);

            var plainPreviews = await GetUnratedSolutionsWithoutGroups(individualSolutions);
            var previews = MergeSolutionPreviews(plainPreviews, groupLatest, individualLatest, groupStudents);

            return previews
                .OrderBy(p => p.PublicationDate)
                .ThenBy(p => p.SolutionId)
                .ThenBy(p => p.TaskId)
                .ThenBy(p => p.StudentId)
                .ToArray();
        }

        private async Task<SolutionCandidate[]> GetLatestGroupSolutionsAsync(long[] taskIds, long[] groupIds)
        {
            var groupSolutions = _solutionsRepository.FindAll(s =>
                taskIds.Contains(s.TaskId) && s.GroupId != null && groupIds.Contains(s.GroupId.Value));
            var groupPool = _solutionsRepository.FindAll(s => s.GroupId != null);

            return await groupSolutions
                .Where(s => !groupPool.Any(next =>
                    next.TaskId == s.TaskId &&
                    next.GroupId == s.GroupId &&
                    (next.PublicationDate > s.PublicationDate ||
                     next.PublicationDate == s.PublicationDate && next.Id > s.Id)))
                .Select(s => new SolutionCandidate
                {
                    TaskId = s.TaskId,
                    GroupId = s.GroupId,
                    SolutionId = s.Id,
                    State = s.State,
                    PublicationDate = s.PublicationDate,
                    HasNonPosted = groupPool.Any(previous =>
                        previous.TaskId == s.TaskId &&
                        previous.GroupId == s.GroupId &&
                        previous.State != SolutionState.Posted)
                })
                .ToArrayAsync();
        }

        private async Task<SolutionCandidate[]> GetLatestIndividualSolutionsAsync(long[] taskIds, string[] studentIds)
        {
            var individualSolutions = _solutionsRepository.FindAll(s =>
                taskIds.Contains(s.TaskId) && studentIds.Contains(s.StudentId) && s.GroupId == null);
            var individualPool = _solutionsRepository.FindAll(s => s.GroupId == null);

            return await individualSolutions
                .Where(s => !individualPool.Any(next =>
                    next.TaskId == s.TaskId &&
                    next.StudentId == s.StudentId &&
                    (next.PublicationDate > s.PublicationDate ||
                     next.PublicationDate == s.PublicationDate && next.Id > s.Id)))
                .Select(s => new SolutionCandidate
                {
                    TaskId = s.TaskId,
                    StudentId = s.StudentId,
                    GroupId = s.GroupId,
                    SolutionId = s.Id,
                    State = s.State,
                    PublicationDate = s.PublicationDate,
                    HasNonPosted = individualPool.Any(previous =>
                        previous.TaskId == s.TaskId &&
                        previous.StudentId == s.StudentId &&
                        previous.State != SolutionState.Posted)
                })
                .ToArrayAsync();
        }

        private static List<SolutionPreviewDto> MergeSolutionPreviews(
            SolutionPreviewDto[] plainPreviews,
            SolutionCandidate[] groupLatest,
            SolutionCandidate[] individualLatest,
            GroupStudents[] groupStudents)
        {
            var individualByStudentTask = individualLatest.ToDictionary(s => (s.TaskId, s.StudentId));
            var groupByTaskGroup = groupLatest.ToDictionary(s => (s.TaskId, s.GroupId!.Value));
            var groupIdsByStudent = groupStudents
                .SelectMany(g => g.StudentIds.Select(studentId => (g.Id, studentId)))
                .GroupBy(x => x.studentId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToArray());
            var groupStudentIds = groupStudents.ToDictionary(g => g.Id, g => g.StudentIds);

            var affectedPairs = new HashSet<(long TaskId, string StudentId)>();
            foreach (var groupSolution in groupLatest)
            {
                foreach (var studentId in groupStudentIds[groupSolution.GroupId!.Value])
                    affectedPairs.Add((groupSolution.TaskId, studentId));
            }

            var previews = new List<SolutionPreviewDto>(plainPreviews);
            previews.RemoveAll(p => affectedPairs.Contains((p.TaskId, p.StudentId)));

            foreach (var pair in affectedPairs)
            {
                var candidates = new List<SolutionCandidate>();
                if (individualByStudentTask.TryGetValue(pair, out var individualSolution))
                    candidates.Add(individualSolution);

                foreach (var groupId in groupIdsByStudent[pair.StudentId])
                {
                    if (groupByTaskGroup.TryGetValue((pair.TaskId, groupId), out var groupSolution))
                        candidates.Add(groupSolution);
                }

                var lastSolution = GetLatestCandidate(candidates);
                if (lastSolution.State != SolutionState.Posted) continue;

                previews.Add(new SolutionPreviewDto
                {
                    StudentId = pair.StudentId,
                    SolutionId = lastSolution.SolutionId,
                    TaskId = pair.TaskId,
                    GroupId = lastSolution.GroupId,
                    PublicationDate = lastSolution.PublicationDate,
                    IsFirstTry = candidates.All(c => !c.HasNonPosted)
                });
            }

            return previews;
        }

        private static SolutionCandidate GetLatestCandidate(List<SolutionCandidate> candidates)
        {
            var lastSolution = candidates[0];
            for (var i = 1; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.PublicationDate > lastSolution.PublicationDate ||
                    candidate.PublicationDate == lastSolution.PublicationDate &&
                    candidate.SolutionId > lastSolution.SolutionId)
                    lastSolution = candidate;
            }

            return lastSolution;
        }

        private async Task<SolutionPreviewDto[]> GetUnratedSolutionsWithoutGroups(
            IQueryable<Solution> individualSolutions)
        {
            var nonPostedPairs = await individualSolutions
                .Where(s => s.State != SolutionState.Posted)
                .Select(s => new { s.TaskId, s.StudentId })
                .Distinct()
                .ToArrayAsync();

            var nonPostedPairsSet = new HashSet<(long TaskId, string StudentId)>(
                nonPostedPairs.Select(p => (p.TaskId, p.StudentId)));

            var individualPool = _solutionsRepository.FindAll(s => s.GroupId == null);
            var previews = await individualSolutions
                .Where(s => !individualPool.Any(next =>
                    next.TaskId == s.TaskId &&
                    next.StudentId == s.StudentId &&
                    (next.PublicationDate > s.PublicationDate ||
                     next.PublicationDate == s.PublicationDate && next.Id > s.Id)))
                .Where(s => s.State == SolutionState.Posted)
                .Select(s => new SolutionPreviewDto
                {
                    StudentId = s.StudentId,
                    SolutionId = s.Id,
                    TaskId = s.TaskId,
                    GroupId = s.GroupId,
                    PublicationDate = s.PublicationDate,
                    IsFirstTry = false
                })
                .OrderBy(s => s.PublicationDate)
                .ThenBy(s => s.SolutionId)
                .ToArrayAsync();

            foreach (var preview in previews)
            {
                preview.IsFirstTry = !nonPostedPairsSet.Contains((preview.TaskId, preview.StudentId));
            }

            return previews;
        }

        public async Task<TaskSolutionsStats[]> GetTaskSolutionsStats(GetTasksSolutionsModel tasksSolutionsModel)
        {
            var unratedSolutions = await GetAllUnratedSolutions(tasksSolutionsModel);
            var statsSolutions = unratedSolutions
                .GroupBy(s => s.TaskId)
                .Select(s => new TaskSolutionsStats
                {
                    TaskId = s.Key,
                    CountUnratedSolutions = s.Count()
                }).ToDictionary(t => t.TaskId);

            return tasksSolutionsModel.TaskIds.Select(t => statsSolutions.TryGetValue(t, out var value)
                ? value
                : new TaskSolutionsStats
                {
                    TaskId = t,
                    CountUnratedSolutions = 0
                }).ToArray();
        }

        public async Task<Solution[]> GetTaskSolutionsFromGroupAsync(long taskId, long groupId)
        {
            return await _solutionsRepository.FindAll(cm => cm.GroupId == groupId).ToArrayAsync();
        }

        public async Task<SolutionActualityDto> GetSolutionActuality(long solutionId)
        {
            var solution = await _solutionsRepository.GetAsync(solutionId) ??
                           throw new ArgumentException(nameof(solutionId));
            var task = await _coursesServiceClient.GetTask(solution.TaskId);
            var isTestWork = task.Tags.Contains(HomeworkTags.Test);

            var solutionsActuality = new SolutionActualityDto
            {
                CommitsActuality = null,
                TestsActuality = null
            };

            var client = CreateGitHubClient();

            var pullRequest = SolutionHelper.TryParsePullRequestUrl(solution.GithubUrl);
            if (pullRequest == null) return solutionsActuality;

            try
            {
                var commits =
                    await client.PullRequest.Commits(pullRequest.Owner, pullRequest.RepoName, pullRequest.Number)
                    ?? Array.Empty<PullRequestCommit>();

                if (isTestWork)
                {
                    var lastSolutionCommit = await _githubSolutionCommitsRepository.TryGetLastBySolutionId(solutionId);
                    solutionsActuality.CommitsActuality =
                        SolutionHelper.GetCommitActuality(commits, lastSolutionCommit);
                }

                if (!(commits.LastOrDefault() is { } lastCommit)) return solutionsActuality;

                var suite = await client.Check.Suite.GetAllForReference(pullRequest.Owner, pullRequest.RepoName,
                    lastCommit.Sha);

                if (suite == null || suite.CheckSuites.Count == 0) return solutionsActuality;

                var conclusion = suite.CheckSuites.Last().Conclusion?.Value;
                if (conclusion == null) return solutionsActuality;

                solutionsActuality.TestsActuality = new SolutionActualityPart
                {
                    isActual = conclusion == CheckConclusion.Success,
                    Comment = conclusion switch
                    {
                        CheckConclusion.Success => "Все тесты успешно пройдены.",
                        CheckConclusion.Failure => "Тесты завершились с ошибками.",
                        var x => $"Тесты завершились со статусом '{x}'."
                    },
                    AdditionalData = conclusion switch
                    {
                        CheckConclusion.Success => "",
                        CheckConclusion.Failure => "",
                        _ => "Some"
                    }
                };
            }
            catch (Exception ex)
            {
                var result = new SolutionActualityPart
                {
                    isActual = false,
                    Comment = $"Ошибка при чтении пулл-реквеста: {ex.Message}",
                    AdditionalData = ""
                };
                solutionsActuality.CommitsActuality = result;
                solutionsActuality.TestsActuality = result;
            }

            return solutionsActuality;
        }

        private async Task TrySaveSolutionCommitsInfo(long solutionId, string solutionUrl)
        {
            var client = CreateGitHubClient();
            var pullRequest = SolutionHelper.TryParsePullRequestUrl(solutionUrl);
            if (pullRequest == null) return;

            var commits = await client.PullRequest.Commits(pullRequest.Owner, pullRequest.RepoName, pullRequest.Number)
                          ?? Array.Empty<PullRequestCommit>();
            var lastCommitSha = commits.LastOrDefault()?.Sha;
            if (lastCommitSha is null) return;

            var lastSolutionCommit = await _githubSolutionCommitsRepository.TryGetLastBySolutionId(solutionId);

            if (lastSolutionCommit == null)
                await _githubSolutionCommitsRepository.AddAsync(new GithubSolutionCommit
                {
                    Id = solutionId,
                    CommitHash = lastCommitSha
                });

            else
                await _githubSolutionCommitsRepository.UpdateAsync(lastSolutionCommit.Id, x => new GithubSolutionCommit
                {
                    CommitHash = lastCommitSha
                });
        }

        private GitHubClient CreateGitHubClient()
        {
            const string productName = "Hwproj";
            var token = _configuration.GetSection("Github")["Token"];

            return new GitHubClient(new ProductHeaderValue(productName))
            {
                Credentials = new Credentials(token)
            };
        }

        private sealed class GroupStudents
        {
            public long Id { get; set; }
            public string[] StudentIds { get; set; } = Array.Empty<string>();
        }

        private sealed class SolutionCandidate
        {
            public long TaskId { get; set; }
            public string StudentId { get; set; } = null!;
            public long? GroupId { get; set; }
            public long SolutionId { get; set; }
            public SolutionState State { get; set; }
            public DateTime PublicationDate { get; set; }
            public bool HasNonPosted { get; set; }
        }
    }
}

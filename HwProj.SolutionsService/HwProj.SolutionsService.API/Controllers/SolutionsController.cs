using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AutoMapper;
using HwProj.CoursesService.Client;
using HwProj.Models.CoursesService;
using HwProj.Models.SolutionsService;
using HwProj.Models.StatisticsService;
using HwProj.SolutionsService.API.Domains;
using HwProj.SolutionsService.API.Models;
using HwProj.SolutionsService.API.Repositories;
using HwProj.SolutionsService.API.Services;
using HwProj.Utils.Auth;
using HwProj.Utils.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HwProj.SolutionsService.API.Controllers
{
    [Route("api/[controller]")]
    [Authorize(AuthenticationSchemes = AuthSchemeConstants.UserIdAuthentication)]
    [ApiController]
    public class SolutionsController : Controller
    {
        private readonly ISolutionsService _solutionsService;
        private readonly ISolutionsRepository _solutionsRepository;
        private readonly IMapper _mapper;
        private readonly ICoursesServiceClient _coursesClient;

        public SolutionsController(
            ISolutionsService solutionsService,
            ISolutionsRepository solutionsRepository,
            IMapper mapper,
            ICoursesServiceClient coursesClient)
        {
            _solutionsService = solutionsService;
            _solutionsRepository = solutionsRepository;
            _coursesClient = coursesClient;
            _mapper = mapper;
        }

        [HttpGet("{solutionId}")]
        public async Task<IActionResult> GetSolution(long solutionId)
        {
            var solution = await _solutionsService.GetSolutionAsync(solutionId);
            return solution == null
                ? NotFound()
                : Ok(solution) as IActionResult;
        }

        [HttpGet("taskSolutions/{taskId}/{studentId}")]
        public async Task<SolutionDto[]> GetTaskSolutionsFromStudent(long taskId, string studentId)
        {
            var solutions = await _solutionsService.GetTaskSolutionsFromStudentAsync(taskId, studentId);
            return _mapper.Map<SolutionDto[]>(solutions);
        }

        [HttpPost("taskSolutions/{studentId}")]
        public async Task<SolutionDto?[]> GetLastTaskSolutions([FromBody] long[] taskIds, string studentId)
        {
            var solutions = await _solutionsService.GetLastTaskSolutions(taskIds, studentId);
            return _mapper.Map<SolutionDto[]>(solutions);
        }

        [HttpPost("{taskId}")]
        [ProducesResponseType(typeof(long), (int)HttpStatusCode.OK)]
        public async Task<IActionResult> PostSolution(long taskId, [FromBody] PostSolutionModel solutionModel)
        {
            var task = await _coursesClient.GetTask(taskId);
            if (!task.CanSendSolution)
                return BadRequest();

            var solution = _mapper.Map<Solution>(solutionModel);
            var solutionId = await _solutionsService.PostOrUpdateAsync(taskId, solution, task);

            return Ok(solutionId);
        }

        [HttpPost("rateSolution/{solutionId}")]
        public async Task<IActionResult> RateSolution(long solutionId,
            [FromBody] RateSolutionModel rateSolutionModel)
        {
            var solution = await _solutionsService.GetSolutionAsync(solutionId);
            var courseSummary = await _coursesClient.GetCourseSummaryByTask(solution.TaskId);

            var lecturerId = Request.GetUserIdFromHeader();
            if (courseSummary != null && lecturerId != null && courseSummary.MentorIds.Contains(lecturerId))
            {
                await _solutionsService.RateSolutionAsync(solutionId, lecturerId, rateSolutionModel.Rating, rateSolutionModel.LecturerComment);
                return Ok();
            }

            return Forbid();
        }

        [HttpPost("rateEmptySolution/{taskId}")]
        public async Task<IActionResult> PostEmptySolutionWithRate(long taskId,
            [FromBody] SolutionViewModel solutionViewModel)
        {
            var solution = _mapper.Map<Solution>(solutionViewModel);
            solution.LecturerId = Request.GetUserIdFromHeader()!;
            if (solution.LecturerId == solution.StudentId)
                solution.LecturerId = null;

            await _solutionsService.PostEmptySolutionWithRateAsync(taskId, solution);

            return Ok();
        }

        [HttpPost("markSolutionFinal/{solutionId}")]
        public async Task MarkSolutionFinal(long solutionId)
        {
            await _solutionsService.MarkSolutionFinal(solutionId);
        }

        [HttpDelete("delete/{solutionId}")]
        public async Task DeleteSolution(long solutionId)
        {
            await _solutionsService.DeleteSolutionAsync(solutionId);
        }

        [HttpPost("{groupId}/{taskId}")]
        public async Task<long> PostSolution(long groupId, long taskId, [FromBody] SolutionViewModel solutionViewModel)
        {
            var task = await _coursesClient.GetTask(taskId);
            var solution = _mapper.Map<Solution>(solutionViewModel);
            solution.GroupId = groupId;
            var solutionId = await _solutionsService.PostOrUpdateAsync(taskId, solution, task);
            return solutionId;
        }

        [HttpGet("{groupId}/taskSolutions/{taskId}")]
        public async Task<SolutionDto[]> GetTaskSolutionsFromGroup(long groupId, long taskId)
        {
            var solutions = await _solutionsService.GetTaskSolutionsFromGroupAsync(taskId, groupId);
            return _mapper.Map<SolutionDto[]>(solutions);
        }

        [HttpGet("getLecturersStat/{courseId}")]
        [ProducesResponseType(typeof(StatisticsLecturerDTO[]), (int)HttpStatusCode.OK)]
        public async Task<IActionResult> GetLecturersStat(long courseId)
        {
            var course = await _coursesClient.GetCourseById(courseId);
            if (course == null) return NotFound();

            var userId = Request.GetUserIdFromHeader();

            if (!course.MentorIds.Contains(userId))
                return Forbid();

            var taskIds = course.Homeworks
                .SelectMany(t => t.Tasks)
                .Select(t => t.Id)
                .ToArray();

            var solutions = await _solutionsRepository.FindAll(t => taskIds.Contains(t.TaskId)).ToListAsync();
            var lecturerStat = solutions
                .Where(s => !string.IsNullOrEmpty(s.LecturerId))
                .GroupBy(s => s.LecturerId)
                .Select(group =>
                {
                    var lecturerId = group.Key;
                    var numberOfSolutions = group.Count();

                    var numberOfUniqueSolutions = group
                        .GroupBy(s => (s.TaskId, s.GroupId?.ToString() ?? s.StudentId))
                        .Count();

                    return new StatisticsLecturerDTO
                    {
                        LecturerId = lecturerId!,
                        NumberOfCheckedSolutions = numberOfSolutions,
                        NumberOfCheckedUniqueSolutions = numberOfUniqueSolutions
                    };
                }).ToList();

            // Дополняем статистику менторами, не проверившими ни одного решения
            var lecturerStatIds = lecturerStat.Select(mentor => mentor.LecturerId);
            var additionalStats = course.MentorIds.Except(lecturerStatIds)
                .Select(mentorId => new StatisticsLecturerDTO
                {
                    LecturerId = mentorId,
                    NumberOfCheckedSolutions = 0,
                    NumberOfCheckedUniqueSolutions = 0
                });
            lecturerStat.AddRange(additionalStats);

            return Ok(lecturerStat);
        }

        [HttpGet("getCourseStat/{courseId}")]
        [ProducesResponseType(typeof(StudentSolutionsTableDto[]), (int)HttpStatusCode.OK)]
        public async Task<IActionResult> GetCourseStat(long courseId)
        {
            var course = await _coursesClient.GetCourseTableContext(courseId);
            if (course == null) return NotFound();

            var taskIds = course.Homeworks
                .SelectMany(t => t.Tasks)
                .Select(t => t.Id)
                .ToArray();

            var userId = Request.GetUserIdFromHeader();
            var isMentor = course.MentorIds.Contains(userId);
            var courseMates = (isMentor
                    ? course.CourseMates.Where(t => t.IsAccepted)
                    : course.CourseMates.Where(t => t.StudentId == userId))
                .ToArray();

            if (courseMates.Length == 0)
                return Ok(Array.Empty<StudentSolutionsTableDto>());

            var courseGroups = course.Groups;
            var solutionsQuery = _solutionsRepository.FindAll(t => taskIds.Contains(t.TaskId));

            if (!isMentor)
            {
                var studentGroupIds = courseGroups
                    .Where(g => g.StudentsIds.Contains(userId))
                    .Select(g => g.Id)
                    .ToArray();

                solutionsQuery = studentGroupIds.Length == 0
                    ? solutionsQuery.Where(s => s.StudentId == userId)
                    : solutionsQuery.Where(s => s.StudentId == userId ||
                                                (s.GroupId != null && studentGroupIds.Contains(s.GroupId.Value)));
            }

            var solutions = taskIds.Length == 0
                ? new List<SolutionDto>()
                : await solutionsQuery.Select(s => new SolutionDto
                {
                    Id = s.Id,
                    GithubUrl = s.GithubUrl,
                    Comment = s.Comment,
                    State = s.State,
                    Rating = s.Rating,
                    StudentId = s.StudentId,
                    LecturerId = s.LecturerId,
                    GroupId = s.GroupId,
                    TaskId = s.TaskId,
                    PublicationDate = s.PublicationDate,
                    IsModified = s.IsModified,
                    RatingDate = s.RatingDate,
                    LecturerComment = s.LecturerComment
                }).ToListAsync();

            var homeworks = course.Homeworks.Where(t => t.Tasks.Any()).ToList();
            var table = SolutionsDomain.GetCourseSolutionsTable(courseMates, homeworks, solutions, courseGroups);

            return Ok(table);
        }

        [HttpGet("getBenchmarkStat/{courseId}")]
        [ProducesResponseType(typeof(StatisticsCourseStudentsBenchmarkDTO), (int)HttpStatusCode.OK)]
        public async Task<IActionResult> GetBenchmarkStats(long courseId)
        {
            var course = await _coursesClient.GetCourseById(courseId);
            if (course == null) return NotFound();

            var taskIds = course.Homeworks
                .SelectMany(t => t.Tasks)
                .Select(t => t.Id)
                .ToArray();
            var solutions = await _solutionsRepository.FindAll(t => taskIds.Contains(t.TaskId)).ToListAsync();

            var averageStudentSolutions = solutions
                .GroupBy(e => new { Id = e.GroupId is { } groupId ? groupId.ToString() : e.StudentId, e.TaskId })
                .Select(e => e
                    .OrderByDescending(s => s.PublicationDate)
                    .FirstOrDefault(s => s.State != SolutionState.Posted))
                .Where(e => e != null)
                .GroupBy(e => e.TaskId)
                .Select(e =>
                {
                    var solutionCount = (double)e.Count();
                    return new StatisticsCourseMeasureSolutionModel
                    {
                        TaskId = e.Key,
                        Rating = e.Sum(s => s.Rating) / solutionCount, // на данный момент берем среднее от сданных решений
                        PublicationDate = new DateTime((long)e.Sum(s => s.PublicationDate.Ticks / solutionCount))
                    };
                }).ToArray();

            var bestStudentSolutions = course.Homeworks
                .SelectMany(e => e.Tasks)
                .Where(e => !e.Tags.Contains(HomeworkTags.BonusTask))
                .Select(task => new StatisticsCourseMeasureSolutionModel
                {
                    TaskId = task.Id,
                    Rating = task.MaxRating,
                    PublicationDate = task.PublicationDate ?? DateTime.MinValue
                }).ToArray();

            var result = new StatisticsCourseStudentsBenchmarkDTO
            {
                CourseId = courseId,
                AverageStudentSolutions = averageStudentSolutions,
                BestStudentSolutions = bestStudentSolutions
            };

            return Ok(result);
        }

        [HttpGet("getTaskStats/{courseId}/{taskId}")]
        [ProducesResponseType(typeof(StudentSolutionsDto[]), (int)HttpStatusCode.OK)]
        public async Task<IActionResult> GetTaskStats(long courseId, long taskId)
        {
            var groups = await _coursesClient.GetAllCourseGroups(courseId);

            var solutions = await _solutionsRepository.FindAll(t => t.TaskId == taskId).ToListAsync();
            var solutionsGroups = solutions.Select(s => s.GroupId).Distinct();
            var taskGroups = groups.Where(g => solutionsGroups.Contains(g.Id));

            var studentsSolutions = SolutionsDomain.GetStudentsSolutions(solutions, taskGroups);
            var result = studentsSolutions.Select(x => new StudentSolutionsDto
            {
                StudentId = x.StudentId,
                Solutions = _mapper.Map<SolutionDto[]>(x.Solutions)
            }).ToArray();

            return Ok(result);
        }

        [HttpPost("allUnrated")]
        public async Task<SolutionPreviewDto[]> GetAllUnratedSolutionsForTasks([FromBody] GetTasksSolutionsModel model)
        {
            return await _solutionsService.GetAllUnratedSolutions(model);
        }

        [HttpGet("taskSolutionsStats")]
        public async Task<TaskSolutionsStats[]> GetTaskSolutionsStats([FromBody] GetTasksSolutionsModel tasksSolutionsModel)
        {
            return await _solutionsService.GetTaskSolutionsStats(tasksSolutionsModel);
        }

        [HttpGet("actuality/{solutionId}")]
        public async Task<SolutionActualityDto> GetSolutionActuality(long solutionId)
        {
            return await _solutionsService.GetSolutionActuality(solutionId);
        }
    }
}
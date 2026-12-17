using System;
using System.Collections.Generic;
using System.Linq;
using System.Transactions;
using System.Threading.Tasks;
using HwProj.CoursesService.API.Models;
using HwProj.CoursesService.API.Repositories;
using HwProj.CoursesService.API.Repositories.Groups;
using HwProj.Models.CoursesService;
using HwProj.Models.ContentService.DTO;
using HwProj.ContentService.Client;
using HwProj.EventBus.Client.Interfaces;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.CoursesService.API.Domains;
using HwProj.Exceptions;
using HwProj.Models.CoursesService.DTO;
using HwProj.Models.Roles;
using HwProj.NotificationService.Events.CoursesService;
using Microsoft.EntityFrameworkCore;

namespace HwProj.CoursesService.API.Services
{
    public class CoursesService : ICoursesService
    {
        private readonly ICoursesRepository _coursesRepository;
        private readonly IHomeworksRepository _homeworksRepository;
        private readonly ITasksRepository _tasksRepository;
        private readonly ICourseMatesRepository _courseMatesRepository;
        private readonly IEventBus _eventBus;
        private readonly IContentServiceClient _contentServiceClient;
        private readonly IGroupsRepository _groupsRepository;
        private readonly ICourseFilterRepository _courseFilterRepository;
        private readonly ICourseFilterService _courseFilterService;
        private readonly CourseContext _context;

        public CoursesService(ICoursesRepository coursesRepository,
            IHomeworksRepository homeworksRepository,
            ITasksRepository tasksRepository,
            ICourseMatesRepository courseMatesRepository,
            IEventBus eventBus,
            IContentServiceClient contentServiceClient,
            IGroupsRepository groupsRepository,
            ICourseFilterRepository courseFilterRepository,
            ICourseFilterService courseFilterService,
            CourseContext context)
        {
            _coursesRepository = coursesRepository;
            _homeworksRepository = homeworksRepository;
            _tasksRepository = tasksRepository;
            _courseMatesRepository = courseMatesRepository;
            _eventBus = eventBus;
            _contentServiceClient = contentServiceClient;
            _groupsRepository = groupsRepository;
            _courseFilterRepository = courseFilterRepository;
            _courseFilterService = courseFilterService;
            _context = context;
        }

        public async Task<Course[]> GetAllAsync()
        {
            // Для списка курсов достаточно полей самого курса, связанные сущности не нужны
            return await _coursesRepository.GetAll().ToArrayAsync();
        }

        public async Task<CourseDTO?> GetByTaskAsync(long taskId, string userId)
        {
            var courseId = await _tasksRepository.GetCourseIdAsync(taskId);
            if (courseId == null) return null;

            return await GetAsync(courseId.Value, userId);
        }

        public async Task<CourseSummaryDTO?> GetCourseSummaryByTaskAsync(long taskId)
        {
            return await _tasksRepository.GetCourseSummaryByTaskAsync(taskId);
        }

        public async Task<CourseTableContextDTO?> GetCourseTableContextAsync(long courseId)
        {
            var course = await _coursesRepository.GetWithCourseMatesAndHomeworksAsync(courseId, withCriteria: false);
            if (course == null) return null;

            var groups = await _groupsRepository.GetGroupsWithGroupMatesByCourse(courseId).ToListAsync();

            return new CourseTableContextDTO
            {
                Id = course.Id,
                MentorIds = course.Mentors.Select(x => x.UserId).ToArray(),
                CourseMates = course.CourseMates.Select(cm => cm.ToCourseMateViewModel()).ToArray(),
                Groups = groups.Select(g => new GroupViewModel
                {
                    Id = g.Id,
                    Name = g.Name,
                    StudentsIds = g.GroupMates.Select(t => t.StudentId).ToArray()
                }).ToArray(),
                Homeworks = course.Homeworks.Select(h => h.ToHomeworkViewModel()).ToArray()
            };
        }

        public async Task<CourseTableContextDTO?> GetCourseTableContextByTaskAsync(long taskId)
        {
            var courseId = await _tasksRepository.GetCourseIdAsync(taskId);
            return courseId == null ? null : await GetCourseTableContextAsync(courseId.Value);
        }

        public async Task<UnratedSolutionsCourseDTO[]> GetUnratedSolutionsCoursesAsync(string userId, long? taskId = null)
        {
            var tasksQuery =
                from course in _context.Courses.AsNoTracking()
                where course.Mentors.Any(m => m.UserId == userId)
                from homework in course.Homeworks
                from task in homework.Tasks
                orderby course.Id, homework.Id, task.Id
                select new
                {
                    CourseId = course.Id,
                    CourseName = course.Name,
                    CourseGroupName = course.GroupName,
                    CourseIsCompleted = course.IsCompleted,
                    HomeworkId = homework.Id,
                    HomeworkTitle = homework.Title,
                    HomeworkTags = homework.Tags,
                    HomeworkHasDeadline = homework.HasDeadline,
                    HomeworkDeadlineDate = homework.DeadlineDate,
                    TaskId = task.Id,
                    TaskTitle = task.Title,
                    TaskHasDeadline = task.HasDeadline,
                    TaskDeadlineDate = task.DeadlineDate
                };

            if (taskId.HasValue)
            {
                var targetTaskId = taskId.Value;
                tasksQuery = tasksQuery.Where(row => row.TaskId == targetTaskId);
            }

            var taskRows = await tasksQuery.ToArrayAsync();
            if (taskRows.Length == 0) return Array.Empty<UnratedSolutionsCourseDTO>();

            var courseIds = taskRows.Select(row => row.CourseId).Distinct().ToArray();
            var acceptedStudents = await _courseMatesRepository
                .FindAll(cm => courseIds.Contains(cm.CourseId) && cm.IsAccepted)
                .Select(cm => new { cm.CourseId, cm.StudentId })
                .ToArrayAsync();

            var acceptedByCourse = acceptedStudents
                .GroupBy(student => student.CourseId)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(student => student.StudentId).Distinct().OrderBy(id => id).ToArray());

            var filters = await _courseFilterRepository.GetAsync(userId, courseIds);
            var filtersByCourse = filters
                .Where(filter => filter.CourseFilter?.Filter != null)
                .GroupBy(filter => filter.CourseId)
                .ToDictionary(group => group.Key, group => group.Last().CourseFilter.Filter);

            var result = new List<UnratedSolutionsCourseDTO>();

            foreach (var courseGroup in taskRows.GroupBy(row => row.CourseId))
            {
                filtersByCourse.TryGetValue(courseGroup.Key, out var filter);

                var homeworkIds = filter?.HomeworkIds;
                var courseRows = homeworkIds != null && homeworkIds.Count > 0
                    ? courseGroup.Where(row => homeworkIds.Contains(row.HomeworkId)).ToArray()
                    : courseGroup.ToArray();

                if (courseRows.Length == 0) continue;

                var studentIds = acceptedByCourse.TryGetValue(courseGroup.Key, out var accepted)
                    ? accepted
                    : Array.Empty<string>();

                var filterStudentIds = filter?.StudentIds;
                if (filterStudentIds != null && filterStudentIds.Count > 0)
                {
                    var allowedStudentIds = filterStudentIds.ToHashSet();
                    studentIds = studentIds.Where(id => allowedStudentIds.Contains(id)).ToArray();
                }

                var firstRow = courseRows[0];
                result.Add(new UnratedSolutionsCourseDTO
                {
                    Id = courseGroup.Key,
                    Name = firstRow.CourseName,
                    GroupName = firstRow.CourseGroupName,
                    IsCompleted = firstRow.CourseIsCompleted,
                    AcceptedStudentIds = studentIds,
                    Tasks = courseRows.Select(row =>
                    {
                        var hasDeadline = row.TaskHasDeadline ?? row.HomeworkHasDeadline;
                        var tags = row.HomeworkTags?.Split(';', StringSplitOptions.RemoveEmptyEntries) ??
                                   Array.Empty<string>();

                        return new UnratedSolutionsTaskDTO
                        {
                            Id = row.TaskId,
                            Title = row.TaskTitle,
                            HomeworkTitle = row.HomeworkTitle,
                            DeadlineDate = row.TaskDeadlineDate ??
                                           (hasDeadline ? row.HomeworkDeadlineDate : null),
                            IsTest = tags.Contains(HomeworkTags.Test)
                        };
                    }).ToArray()
                });
            }

            return result.ToArray();
        }

        public async Task<CourseDTO?> GetAsync(long id, string userId = "", bool asView = false)
        {
            var course = await _coursesRepository.GetWithCourseMatesAndHomeworksAsync(id, withCriteria: asView);
            if (course == null) return null;

            CourseDomain.FillTasksInCourses(course);

            var groups = await _groupsRepository.GetGroupsWithGroupMatesByCourse(course.Id).ToListAsync();
            var courseDto = course.ToCourseDto();
            courseDto.Groups = groups.Select(g =>
                new GroupViewModel
                {
                    Id = g.Id,
                    Name = g.Name,
                    StudentsIds = g.GroupMates.Select(t => t.StudentId).ToArray()
                }).ToArray();

            var result = userId == string.Empty ? courseDto : await _courseFilterService.ApplyFilter(courseDto, userId);
            return result;
        }

        public async Task<CourseDTO?> GetForEditingAsync(long id)
        {
            var course = await _coursesRepository.GetWithHomeworksAsync(id);
            return course?.ToCourseDto();
        }

        public async Task<long> AddAsync(CreateCourseViewModel courseViewModel, string mentorId)
        {
            var courseTemplate = courseViewModel.ToCourseTemplate();
            Course? baseCourse = null;

            if (courseViewModel.BaseCourseId != null)
            {
                baseCourse = await _coursesRepository.GetWithHomeworksAsync(courseViewModel.BaseCourseId.Value);
                if (baseCourse == null) throw new InvalidOperationException("Базовый курс не найден");
                if (!baseCourse.Mentors.Any(m => m.UserId == mentorId))
                    throw new ForbiddenException(
                        $"Пользователь с id{mentorId} не является ментором указанного базового курса");
            }

            courseTemplate.Homeworks =
                baseCourse?.Homeworks.Select(h => h.ToHomeworkTemplate()).ToList() ??
                new List<HomeworkTemplate>();

            using var transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

            var newCourse = await AddFromTemplateAsync(courseTemplate, courseViewModel.StudentIDs, mentorId);

            if (baseCourse != null)
            {
                var sourceHwIds = baseCourse.Homeworks.Select(hw => hw.Id);
                var targetHwIds = newCourse.Homeworks.Select(hw => hw.Id);

                var homeworksMapping = sourceHwIds
                    .Zip(targetHwIds, (source, target) => new ScopeMappingDto
                    {
                        Source = source,
                        Target = target
                    }).ToList();

                if (homeworksMapping.Count > 0)
                {
                    var result = await _contentServiceClient.TransferFilesFromCourse(new CourseFilesTransferDto
                    {
                        SourceCourseId = baseCourse.Id,
                        TargetCourseId = newCourse.Id,
                        HomeworksMapping = homeworksMapping
                    });

                    if (!result.Succeeded) throw new TransactionAbortedException(string.Join("\n", result.Errors));
                }
            }

            transactionScope.Complete();
            return newCourse.Id;
        }

        private async Task<Course> AddFromTemplateAsync(CourseTemplate courseTemplate, List<string> studentIds,
            string mentorId)
        {
            using var transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

            var course = courseTemplate.ToCourse();
            course.Mentors = new List<CourseMentor> { new CourseMentor { UserId = mentorId } };
            course.InviteCode = Guid.NewGuid().ToString();
            var courseId = await _coursesRepository.AddAsync(course);

            var homeworks = courseTemplate.Homeworks.Select(hwTemplate => hwTemplate.ToHomework(courseId));
            var homeworkIds = await _homeworksRepository.AddRangeAsync(homeworks);

            var tasks = courseTemplate.Homeworks.SelectMany((hwTemplate, i) =>
                hwTemplate.Tasks.Select(taskTemplate => taskTemplate.ToHomeworkTask(homeworkIds[i])));
            await _tasksRepository.AddRangeAsync(tasks);

            if (studentIds.Any())
            {
                var students = studentIds.Select(studentId => new CourseMate
                {
                    CourseId = courseId,
                    StudentId = studentId,
                    IsAccepted = true
                }).ToArray();

                await _courseMatesRepository.AddRangeAsync(students);

                foreach (var student in students)
                {
                    _eventBus.Publish(new LecturerAcceptToCourseEvent
                    {
                        CourseId = courseId,
                        CourseName = course.Name,
                        MentorIds = string.Join("/", course.Mentors.Select(m => m.UserId)),
                        StudentId = student.StudentId
                    });
                }
            }

            transactionScope.Complete();

            var result = await _coursesRepository.GetAsync(courseId);
            return result;
        }

        public async Task DeleteAsync(long id)
        {
            await _coursesRepository.DeleteAsync(id);
        }

        public async Task UpdateAsync(long courseId, Course updated)
        {
            await _coursesRepository.UpdateAsync(courseId, c => new Course
            {
                Name = updated.Name,
                GroupName = updated.GroupName,
                IsCompleted = updated.IsCompleted,
                IsOpen = updated.IsOpen
            });
        }

        public async Task<bool> AddStudentAsync(long courseId, string studentId)
        {
            var course = await _coursesRepository.GetAsync(courseId);
            var cm = await _courseMatesRepository.FindAsync(cm => cm.CourseId == courseId && cm.StudentId == studentId);

            if (course == null || cm != null)
                return false;

            var courseMate = new CourseMate
            {
                CourseId = courseId,
                StudentId = studentId,
                IsAccepted = false
            };

            await _courseMatesRepository.AddAsync(courseMate);

            var mentorIds = await _context.CourseMentors
                .Where(m => m.CourseId == courseId)
                .Select(m => m.UserId)
                .ToArrayAsync();

            _eventBus.Publish(new NewCourseMateEvent
            {
                CourseId = courseId,
                CourseName = course.Name,
                MentorIds = string.Join("/", mentorIds),
                StudentId = studentId,
                IsAccepted = false
            });

            return true;
        }

        public async Task<bool> AcceptCourseMateAsync(long courseId, string studentId)
        {
            var course = await _coursesRepository.GetAsync(courseId);
            var cm = await _courseMatesRepository.FindAsync(cm => cm.CourseId == courseId && cm.StudentId == studentId);

            if (course == null || cm == null)
                return false;

            await _courseMatesRepository.UpdateAsync(cm.Id, cm => new CourseMate { IsAccepted = true });

            var mentorIds = await _context.CourseMentors
                .Where(m => m.CourseId == courseId)
                .Select(m => m.UserId)
                .ToArrayAsync();

            _eventBus.Publish(new LecturerAcceptToCourseEvent
            {
                CourseId = courseId,
                CourseName = course.Name,
                MentorIds = string.Join("/", mentorIds),
                StudentId = studentId
            });

            return true;
        }

        public async Task<bool> RejectCourseMateAsync(long courseId, string studentId)
        {
            var course = await _coursesRepository.GetAsync(courseId);
            var cm = await _courseMatesRepository.FindAsync(cm => cm.CourseId == courseId && cm.StudentId == studentId);

            if (course == null || cm == null)
                return false;

            await _courseMatesRepository.DeleteAsync(cm.Id);

            var mentorIds = await _context.CourseMentors
                .Where(m => m.CourseId == courseId)
                .Select(m => m.UserId)
                .ToArrayAsync();

            _eventBus.Publish(new LecturerRejectToCourseEvent
            {
                CourseId = courseId,
                CourseName = course.Name,
                MentorIds = string.Join("/", mentorIds),
                StudentId = studentId
            });
            return true;
        }

        public async Task<CourseDTO[]> GetUserCoursesAsync(string userId, string role)
        {
            var isMentor = role == Roles.LecturerRole || role == Roles.ExpertRole;

            var courses = isMentor
                ? _coursesRepository.FindAll(c => c.Mentors.Any(m => m.UserId == userId))
                : _coursesRepository.FindAll(c => c.CourseMates.Any(cm => cm.IsAccepted && cm.StudentId == userId));

            var coursesWithValues = await courses
                .Include(c => c.Mentors)
                .AsSplitQuery()
                .Include(c => c.CourseMates)
                .Include(c => c.Homeworks.OrderBy(h => h.Id)).ThenInclude(t => t.Tasks.OrderBy(x => x.Id))
                .ToArrayAsync();

            CourseDomain.FillTasksInCourses(coursesWithValues);

            var result = await _courseFilterService.ApplyFiltersToCourses(
                userId, coursesWithValues.Select(c => c.ToCourseDto()).ToArray());

            if (role == Roles.ExpertRole)
            {
                foreach (var courseDto in result)
                {
                    courseDto.TaskId = courseDto.Homeworks
                        .SelectMany(h => h.Tasks)
                        .FirstOrDefault()?.Id;
                }
            }

            return result;
        }

        public async Task<bool> AcceptLecturerAsync(long courseId, string lecturerEmail, string lecturerId)
        {
            var course = await _coursesRepository.GetAsync(courseId);
            if (course == null) return false;

            var alreadyMentor = await _context.CourseMentors
                .AnyAsync(m => m.CourseId == courseId && m.UserId == lecturerId);

            if (!alreadyMentor)
            {
                await _context.CourseMentors.AddAsync(new CourseMentor
                {
                    CourseId = courseId,
                    UserId = lecturerId
                });
                await _context.SaveChangesAsync();

                _eventBus.Publish(new LecturerInvitedToCourseEvent
                {
                    CourseId = courseId,
                    CourseName = course.Name,
                    MentorId = lecturerId,
                    MentorEmail = lecturerEmail
                });
                //TODO: remove
                await RejectCourseMateAsync(courseId, lecturerId);
            }

            return true;
        }

        public async Task<string[]> GetCourseLecturers(long courseId)
        {
            return await _context.CourseMentors
                .Where(m => m.CourseId == courseId)
                .Select(m => m.UserId)
                .ToArrayAsync();
        }

        public async Task<bool> HasStudent(long courseId, string studentId)
        {
            var student =
                await _courseMatesRepository.FindAsync(x => x.CourseId == courseId && x.StudentId == studentId);
            return student != null;
        }

        public async Task<bool> UpdateStudentCharacteristics(long courseId, string studentId,
            StudentCharacteristicsDto characteristics)
        {
            var courseMate =
                await _courseMatesRepository.FindAll(x => x.CourseId == courseId && x.StudentId == studentId)
                    .Include(x => x.Characteristics)
                    .SingleOrDefaultAsync();

            if (courseMate == null) return false;

            var tags = string.Join(";", characteristics.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct());

            var hasCharacteristic = courseMate.Characteristics != null;

            courseMate.Characteristics ??= new StudentCharacteristics();
            courseMate.Characteristics.CourseMateId = courseMate.Id;
            courseMate.Characteristics.Description = characteristics.Description;
            courseMate.Characteristics.Tags = tags;

            _context.Attach(courseMate);
            _context.Entry(courseMate).State = EntityState.Modified;
            _context.Entry(courseMate.Characteristics).State =
                hasCharacteristic ? EntityState.Modified : EntityState.Added;

            await _context.SaveChangesAsync();
            return true;
        }
    }
}

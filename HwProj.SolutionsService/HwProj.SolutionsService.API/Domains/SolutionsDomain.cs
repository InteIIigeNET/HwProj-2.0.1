using System;
using System.Collections.Generic;
using System.Linq;
using HwProj.Models.CoursesService.ViewModels;
using HwProj.Models.SolutionsService;
using HwProj.SolutionsService.API.Models;

namespace HwProj.SolutionsService.API.Domains
{
    public static class SolutionsDomain
    {
        public static StudentSolutionsTableDto[] GetCourseSolutionsTable(
            IEnumerable<CourseMateViewModel> courseMates,
            IReadOnlyCollection<HomeworkViewModel> homeworks,
            IReadOnlyCollection<SolutionDto> solutions,
            IReadOnlyCollection<GroupViewModel> groups)
        {
            var personalSolutions = new Dictionary<(long TaskId, string StudentId), List<SolutionDto>>();
            var groupSolutions = new Dictionary<(long TaskId, long GroupId), List<SolutionDto>>();

            foreach (var solution in solutions)
            {
                var personalKey = (solution.TaskId, solution.StudentId);
                if (!personalSolutions.TryGetValue(personalKey, out var personal))
                {
                    personal = new List<SolutionDto>();
                    personalSolutions[personalKey] = personal;
                }

                personal.Add(solution);

                if (solution.GroupId is { } groupId)
                {
                    var groupKey = (solution.TaskId, groupId);
                    if (!groupSolutions.TryGetValue(groupKey, out var byGroup))
                    {
                        byGroup = new List<SolutionDto>();
                        groupSolutions[groupKey] = byGroup;
                    }

                    byGroup.Add(solution);
                }
            }

            var studentGroupIds = new Dictionary<string, List<long>>();
            foreach (var group in groups)
            {
                foreach (var studentId in group.StudentsIds)
                {
                    if (!studentGroupIds.TryGetValue(studentId, out var groupIds))
                    {
                        groupIds = new List<long>();
                        studentGroupIds[studentId] = groupIds;
                    }

                    groupIds.Add(group.Id);
                }
            }

            var result = new List<StudentSolutionsTableDto>();

            foreach (var mate in courseMates)
            {
                studentGroupIds.TryGetValue(mate.StudentId, out var studentGroups);

                var homeworkDtos = new List<StudentSolutionsTableHomeworkDto>(homeworks.Count);
                foreach (var homework in homeworks)
                {
                    var taskDtos = new List<StudentSolutionsTableTaskDto>(homework.Tasks.Count);
                    foreach (var task in homework.Tasks)
                    {
                        var cellSolutions = new Dictionary<long, SolutionDto>();

                        if (personalSolutions.TryGetValue((task.Id, mate.StudentId), out var ownSolutions))
                        {
                            foreach (var solution in ownSolutions)
                                cellSolutions[solution.Id] = solution;
                        }

                        if (studentGroups != null)
                        {
                            foreach (var groupId in studentGroups)
                            {
                                if (!groupSolutions.TryGetValue((task.Id, groupId), out var solutionsByGroup))
                                    continue;

                                foreach (var solution in solutionsByGroup)
                                    cellSolutions[solution.Id] = solution;
                            }
                        }

                        var solutionsList = cellSolutions.Values.ToList();
                        if (solutionsList.Count > 1)
                            solutionsList.Sort(CompareSolutions);

                        taskDtos.Add(new StudentSolutionsTableTaskDto
                        {
                            Id = task.Id,
                            Solutions = solutionsList
                        });
                    }

                    homeworkDtos.Add(new StudentSolutionsTableHomeworkDto
                    {
                        Id = homework.Id,
                        Tasks = taskDtos
                    });
                }

                result.Add(new StudentSolutionsTableDto
                {
                    StudentId = mate.StudentId,
                    Homeworks = homeworkDtos
                });
            }

            return result.ToArray();
        }

        public static StudentSolutions[] GetStudentsSolutions(List<Solution> solutions,
            IEnumerable<GroupViewModel> groups)
        {
            return solutions
                .GroupBy(t => t.GroupId)
                .SelectMany(t => t.Key == null
                    ? t.GroupBy(s => s.StudentId)
                        .Select(studentSolutionsWithoutGroup => new StudentSolutions()
                        {
                            StudentId = studentSolutionsWithoutGroup.Key,
                            Solutions = studentSolutionsWithoutGroup.ToArray()
                        })
                    : groups.FirstOrDefault(x => x.Id == t.Key) is { } group && t.ToArray() is { } groupSolutions
                        ? group.StudentsIds
                            .Select(studentId => new StudentSolutions()
                            {
                                StudentId = studentId,
                                Solutions = groupSolutions
                            })
                        : Enumerable.Empty<StudentSolutions>())
                .GroupBy(s => s.StudentId)
                .Select(g => new StudentSolutions
                {
                    StudentId = g.Key,
                    Solutions = g.SelectMany(s => s.Solutions)
                        .OrderBy(s => s.PublicationDate)
                        .ToArray()
                })
                .ToArray();
        }

        private static int CompareSolutions(SolutionDto left, SolutionDto right)
        {
            var dateComparison = left.PublicationDate.CompareTo(right.PublicationDate);
            return dateComparison != 0 ? dateComparison : left.Id.CompareTo(right.Id);
        }
    }

    public class StudentSolutions
    {
        public string StudentId { get; set; } = string.Empty;
        public Solution[] Solutions { get; set; } = Array.Empty<Solution>();
    }
}

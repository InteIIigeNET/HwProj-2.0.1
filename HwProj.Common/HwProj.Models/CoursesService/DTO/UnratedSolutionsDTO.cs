using System;

namespace HwProj.Models.CoursesService.DTO
{
    public class UnratedSolutionsCourseDTO
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string GroupName { get; set; } = string.Empty;
        public bool IsCompleted { get; set; }
        public string[] AcceptedStudentIds { get; set; } = Array.Empty<string>();
        public UnratedSolutionsTaskDTO[] Tasks { get; set; } = Array.Empty<UnratedSolutionsTaskDTO>();
    }

    public class UnratedSolutionsTaskDTO
    {
        public long Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string HomeworkTitle { get; set; } = string.Empty;
        public DateTime? DeadlineDate { get; set; }
        public bool IsTest { get; set; }
    }
}

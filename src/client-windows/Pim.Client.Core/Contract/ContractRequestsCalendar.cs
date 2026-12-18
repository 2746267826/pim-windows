namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) GetCalendars = ("GET", "/api/v1/calendar/calendars");
    internal static readonly (string Method, string Path) GetCalendarEvents = ("GET", "/api/v1/calendar/events");
    internal static readonly (string Method, string Path) CreateCalendarEvent = ("POST", "/api/v1/calendar/events");
    internal static readonly (string Method, string Path) GetTaskBooks = ("GET", "/api/v1/calendar/task-books");
    internal static readonly (string Method, string Path) GetTasks = ("GET", "/api/v1/calendar/tasks");
    internal static readonly (string Method, string Path) CreateTask = ("POST", "/api/v1/calendar/tasks");
    internal static readonly (string Method, string Path) UpdateTask = ("PUT", "/api/v1/calendar/tasks/{id}");
}

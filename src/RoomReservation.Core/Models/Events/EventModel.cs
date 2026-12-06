using System.ComponentModel.DataAnnotations;

using RoomReservation.Core.Enums;

namespace RoomReservation.Core.Models.Events
{
    public record EventModel
    (
        [Required] string Name,
        [Required] DateOnly StartDate,
        [Required] DateOnly EndDate,
        [Required] bool IsClosed,
        TimeOnly? StartTime,
        TimeOnly? EndTime,
        EventPriority Priority
    );
}

using RoomReservation.Core.Entities;
using RoomReservation.Core.Enums;
using RoomReservation.Core.Extensions;
using RoomReservation.Core.Filters;
using RoomReservation.Core.Interfaces;
using RoomReservation.Core.Models;
using RoomReservation.Core.Models.Events;
using RoomReservation.Core.Models.Reservations;
using RoomReservation.Core.Results.Common;

namespace RoomReservation.Core.Services
{
    public class EventService(
        IEventRepository eventRepository,
        IAvailabilityRepository availabilityRepository,
        IAvailabilityService availabilityService,
        IReservationService reservationService,
        IRoomRepository roomRepository,
        IUnitOfWork unitOfWork,
        TimeProvider timeProvider) : IEventService
    {
        public IReadOnlyList<Event> GetConflictingEvents(IReadOnlyList<Guid> roomIds, DateOnly startDate, DateOnly endDate, EventPriority priority, IReadOnlyList<Event> existingEvents, Guid? excludeEventId = null)
        {
            var relevantEvents = existingEvents.Where(e => excludeEventId is null || e.Id != excludeEventId);

            var conflictingEvents = new List<Event>();

            foreach (var existingEvent in relevantEvents)
            {
                if (existingEvent.Priority != priority)
                    continue;

                bool noDateOverlap = endDate < existingEvent.StartDate || existingEvent.EndDate < startDate;
                if (noDateOverlap)
                    continue;

                bool sharesRoom = existingEvent.Rooms.Any(r => roomIds.Contains(r.Id));
                if (sharesRoom)
                    conflictingEvents.Add(existingEvent);
            }

            return conflictingEvents;
        }

        public async Task<ResultT<Event>> CreateAsync(IReadOnlyList<Guid> roomIds, EventModel request, bool force = false)
        {
            var rooms = await roomRepository.GetByIdsAsync(roomIds);
            if (rooms.Count != roomIds.Count)
                return new Error("One or more rooms not found", ErrorType.NotFound);

            var validationResult = IsEventValid(request);
            if (!validationResult.IsSuccess)
                return validationResult.Error;

            var existingEvents = await eventRepository.GetActiveByRoomIdsAsync(roomIds);
            var conflictingEvents = GetConflictingEvents(roomIds, request.StartDate, request.EndDate, request.Priority, existingEvents);
            if (conflictingEvents.Any())
                return EventConflict(conflictingEvents);

            var newEvent = new Event
            {
                Name = request.Name,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                IsClosed = request.IsClosed,
                StartTime = request.StartTime,
                EndTime = request.EndTime,
                Priority = request.Priority,
                Rooms = [.. rooms],
            };

            var availabilities = await availabilityRepository.GetByRoomIdsAsync(roomIds);
            var conflictingReservations = await availabilityService.GetConflictingReservationsForRoomsAsync(
                roomIds,
                availabilities,
                [.. existingEvents, newEvent],
                request.StartDate,
                request.EndDate);
            if (!force && conflictingReservations.Any())
                return ReservationConflict(conflictingReservations);

            eventRepository.Add(newEvent);
            await reservationService.BulkForceCancelAsync(conflictingReservations, "Administrative changes");
            await unitOfWork.SaveChangesAsync();

            return ResultT<Event>.Success(newEvent);
        }

        public async Task<Result> DeleteAsync(Guid eventId, bool force = false)
        {
            var existingEvent = await eventRepository.GetByIdAsync(eventId);
            if (existingEvent is null)
                return new Error("Event not found", ErrorType.NotFound);

            if (existingEvent.EndDate < timeProvider.WarsawToday())
                return new Error("Past events cannot be deleted", ErrorType.BadRequest);

            var roomIds = existingEvent.Rooms.Select(r => r.Id).ToList();

            var otherEvents = await eventRepository.GetActiveByRoomIdsAsync(roomIds);
            var remainingEvents = otherEvents.Where(e => e.Id != eventId).ToList();

            var availabilities = await availabilityRepository.GetByRoomIdsAsync(roomIds);

            var conflicts = await availabilityService.GetConflictingReservationsForRoomsAsync(
                roomIds,
                availabilities,
                remainingEvents,
                existingEvent.StartDate,
                existingEvent.EndDate);
            if (!force && conflicts.Any())
                return ReservationConflict(conflicts);

            eventRepository.Remove(existingEvent);
            await reservationService.BulkForceCancelAsync(conflicts, "Administrative changes to room availability");
            await unitOfWork.SaveChangesAsync();

            return Result.Success();
        }

        public async Task<ResultT<PagedList<Event>>> GetAllAsync(EventFilter filters)
        {
            var events = await eventRepository.GetFilteredAsync(filters);
            return ResultT<PagedList<Event>>.Success(events);
        }

        public async Task<ResultT<Event>> GetByIdAsync(Guid eventId)
        {
            var ev = await eventRepository.GetByIdAsync(eventId);
            if (ev is null)
                return new Error("Event not found", ErrorType.NotFound);

            return ResultT<Event>.Success(ev);
        }

        public async Task<ResultT<Event>> UpdateAsync(Guid eventId, IReadOnlyList<Guid> roomIds, EventModel request, bool force = false)
        {
            var toUpdate = await eventRepository.GetByIdAsync(eventId);
            if (toUpdate is null)
                return new Error("Event not found", ErrorType.NotFound);

            var rooms = await roomRepository.GetByIdsAsync(roomIds);
            if (rooms.Count != roomIds.Count)
                return new Error("One or more rooms not found", ErrorType.NotFound);

            var validationResult = IsEventValid(request, unchangedStartDate: toUpdate.StartDate);
            if (!validationResult.IsSuccess)
                return validationResult.Error;

            var otherEvents = await eventRepository.GetActiveByRoomIdsAsync(roomIds);
            var conflictingEvents = GetConflictingEvents(roomIds, request.StartDate, request.EndDate, request.Priority, otherEvents, excludeEventId: eventId);
            if (conflictingEvents.Any())
                return EventConflict(conflictingEvents);

            var candidate = new Event
            {
                Id = toUpdate.Id,
                Name = request.Name,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                IsClosed = request.IsClosed,
                StartTime = request.StartTime,
                EndTime = request.EndTime,
                Priority = request.Priority,
                Rooms = [.. rooms],
            };

            var affectedRoomIds = toUpdate.Rooms.Select(r => r.Id).Union(roomIds).ToList();
            var remainingEvents = (await eventRepository.GetActiveByRoomIdsAsync(affectedRoomIds))
                .Where(e => e.Id != eventId);
            var availabilities = await availabilityRepository.GetByRoomIdsAsync(affectedRoomIds);

            var affectedFrom = toUpdate.StartDate < request.StartDate ? toUpdate.StartDate : request.StartDate;
            var affectedTo = toUpdate.EndDate > request.EndDate ? toUpdate.EndDate : request.EndDate;
            var conflictingReservations = await availabilityService.GetConflictingReservationsForRoomsAsync(
                affectedRoomIds,
                availabilities,
                [.. remainingEvents, candidate],
                affectedFrom,
                affectedTo);
            if (!force && conflictingReservations.Any())
                return ReservationConflict(conflictingReservations);

            toUpdate.Name = request.Name;
            toUpdate.StartDate = request.StartDate;
            toUpdate.EndDate = request.EndDate;
            toUpdate.IsClosed = request.IsClosed;
            toUpdate.StartTime = request.StartTime;
            toUpdate.EndTime = request.EndTime;
            toUpdate.Priority = request.Priority;
            toUpdate.Rooms = [.. rooms];

            await reservationService.BulkForceCancelAsync(conflictingReservations, "Administrative changes");
            await unitOfWork.SaveChangesAsync();

            return ResultT<Event>.Success(toUpdate);
        }

        private Result IsEventValid(EventModel request, DateOnly? unchangedStartDate = null)
        {
            if (request.IsClosed && (request.StartTime is not null || request.EndTime is not null))
                return new Error("Cannot specify start or end times for closed event", ErrorType.BadRequest);

            if (!request.IsClosed && (request.StartTime is null || request.EndTime is null))
                return new Error("Missing start or end time for open event", ErrorType.BadRequest);

            if (request.StartDate > request.EndDate)
                return new Error("Start date is after end date", ErrorType.BadRequest);

            var keepsStartDate = unchangedStartDate is not null && request.StartDate == unchangedStartDate;
            if (request.StartDate < timeProvider.WarsawToday() && !keepsStartDate)
                return new Error("Start date is in the past", ErrorType.BadRequest);

            if (request.EndDate < timeProvider.WarsawToday())
                return new Error("End date is in the past", ErrorType.BadRequest);

            return Result.Success();
        }

        private static ConflictError<ConflictingEventModel> EventConflict(IEnumerable<Event> events)
            => new("One or more rooms already have an overlapping event", [.. events.Select(ConflictingEventModel.From)]);

        private static ConflictError<ConflictingReservationModel> ReservationConflict(IEnumerable<Reservation> reservations)
            => new("Conflicting reservations found", [.. reservations.Select(ConflictingReservationModel.From)]);
    }
}

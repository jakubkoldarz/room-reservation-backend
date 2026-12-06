using RoomReservation.Core.Entities;
using RoomReservation.Core.Enums;
using RoomReservation.Core.Interfaces;
using RoomReservation.Core.Models.Availability;
using RoomReservation.Core.Models.Reservations;
using RoomReservation.Core.Models.Rooms;
using RoomReservation.Core.Results.Common;

namespace RoomReservation.Core.Services
{
    public class AvailabilityService(
        IAvailabilityRepository availabilityRepository,
        IReservationRepository reservationRepository,
        IEventRepository eventRepository,
        IRoomRepository roomRepository) : IAvailabilityService
    {
        public async Task<Result> AreAvailabilitiesValid(
            IReadOnlyList<Availability> availabilities,
            Guid? boundingBuildingId = null)
        {
            if (availabilities.Count == 0)
                return new Error("Invalid availabilities: empty list", ErrorType.BadRequest);

            if (availabilities.Any(a => a.StartTime >= a.EndTime))
                return new Error("Invalid availability: start time is not before end time", ErrorType.BadRequest);

            bool hasDuplicateDays = availabilities.Select(a => a.DayOfWeek).Distinct().Count() != availabilities.Count;
            if (hasDuplicateDays)
                return new Error("Invalid availability: duplicate days found", ErrorType.Conflict);

            if (boundingBuildingId is not null)
            {
                var boundingAvailabilities = await availabilityRepository.GetByBuildingAsync(boundingBuildingId.Value);

                var fitsWithinBounds = IsWithinBuildingBounds(availabilities, boundingAvailabilities);
                if (!fitsWithinBounds)
                    return new Error("Invalid availability: does not fit within building bounds", ErrorType.Conflict);
            }

            return Result.Success();
        }

        public async Task<IReadOnlyList<Availability>> GetAllForRoomAsync(Guid roomId)
        {
            return await availabilityRepository.GetByRoomAsync(roomId);
        }

        public async Task<AvailabilityResolution> ResolveAvailabilityAsync(Guid roomId, DateOnly date)
        {
            var availabilities = await availabilityRepository.GetByRoomAsync(roomId);
            var events = await eventRepository.GetActiveByRoomAsync(roomId);

            return ResolveAvailability(roomId, date, availabilities, events);
        }

        public async Task<IReadOnlyList<Reservation>> GetConflictingReservationsForRoomAsync(Guid roomId, IReadOnlyList<Availability> availabilities, IReadOnlyList<Event> events)
        {
            var conflictingReservations = new List<Reservation>();
            var activeReservations = await reservationRepository.GetActiveFutureByRoomAsync(roomId);

            foreach (var reservation in activeReservations)
            {
                var resolution = ResolveAvailability(roomId, reservation.Date, availabilities, events);
                if (!resolution.Covers(reservation.StartTime, reservation.EndTime))
                    conflictingReservations.Add(reservation);
            }

            return conflictingReservations;
        }

        public async Task<IReadOnlyList<Reservation>> GetConflictingReservationsForRoomsAsync(IReadOnlyList<Guid> roomIds, IReadOnlyList<Availability> availabilities, IReadOnlyList<Event> events, DateOnly from, DateOnly to)
        {
            var conflictingReservations = new List<Reservation>();
            var activeReservations = await reservationRepository.GetActiveFutureByRoomIdsAsync(roomIds, from, to);
            var groupedReservations = activeReservations.GroupBy(r => r.RoomId);

            foreach (var roomGroup in groupedReservations)
            {
                var roomId = roomGroup.Key;

                foreach (var reservation in roomGroup)
                {
                    var resolution = ResolveAvailability(roomId, reservation.Date, availabilities, events);
                    if (!resolution.Covers(reservation.StartTime, reservation.EndTime))
                        conflictingReservations.Add(reservation);
                }
            }

            return conflictingReservations;
        }

        public bool IsWithinBuildingBounds(IReadOnlyList<Availability> roomAvailabilities, IReadOnlyList<Availability> buildingAvailabilities)
        {
            foreach (var room in roomAvailabilities)
            {
                var building = buildingAvailabilities.FirstOrDefault(b => b.DayOfWeek == room.DayOfWeek);
                if (building is null) return false;

                if (room.StartTime < building.StartTime || room.EndTime > building.EndTime)
                    return false;
            }
            return true;
        }

        private static Event? WinningEvent(Guid roomId, DateOnly date, IReadOnlyList<Event> events)
        {
            Event? winner = null;
            foreach (var ev in events)
            {
                var coversDate = ev.StartDate <= date && date <= ev.EndDate;
                if (!coversDate || !ev.Rooms.Any(r => r.Id == roomId))
                    continue;

                if (winner is null || ev.Priority > winner.Priority)
                    winner = ev;
            }
            return winner;
        }

        private static AvailabilityResolution ResolveAvailability(
            Guid roomId,
            DateOnly date,
            IReadOnlyList<Availability> availabilities,
            IReadOnlyList<Event> events)
        {
            var activeEvent = WinningEvent(roomId, date, events);

            if (activeEvent is not null)
            {
                if (activeEvent.IsClosed) return new AvailabilityResolution(true, null, null);
                return new AvailabilityResolution(false, activeEvent.StartTime, activeEvent.EndTime);
            }

            var availability = availabilities.FirstOrDefault(a => a.RoomId == roomId && a.DayOfWeek == date.DayOfWeek);
            if (availability is not null)
                return new AvailabilityResolution(false, availability.StartTime, availability.EndTime);

            return new AvailabilityResolution(true, null, null);
        }

        public async Task<IReadOnlyList<Room>> GetConflictingRoomsAsync(Guid buildingId, IReadOnlyList<Availability> newAvailabilities)
        {
            var allRooms = await roomRepository.GetByBuildingIdAsync(buildingId);
            if (!allRooms.Any())
                return [];

            var conflictingRooms = new List<Room>();
            foreach (var room in allRooms)
            {
                var isWithinBounds = IsWithinBuildingBounds([.. room.Availabilities], newAvailabilities);
                if (!isWithinBounds)
                    conflictingRooms.Add(room);
            }
            return conflictingRooms;
        }

        public async Task<ResultT<IReadOnlyList<Reservation>>> ReplaceIfValidForRoomAsync(Room room, IReadOnlyList<AvailabilityModel> models, bool force = false)
        {
            var newAvailabilities = models.Select(a => a.ToEntity(roomId: room.Id)).ToList();

            var validationResult = await AreAvailabilitiesValid(newAvailabilities, boundingBuildingId: room.BuildingId);
            if (!validationResult.IsSuccess)
                return validationResult.Error;

            var events = await eventRepository.GetActiveByRoomAsync(room.Id);
            var conflicts = await GetConflictingReservationsForRoomAsync(room.Id, newAvailabilities, events);
            if (!force && conflicts.Any())
            {
                return new ConflictError<ConflictingReservationModel>("Conflicting reservations found", [.. conflicts.Select(ConflictingReservationModel.From)]);
            }

            await availabilityRepository.ReplaceForRoomAsync(room.Id, newAvailabilities);
            return ResultT<IReadOnlyList<Reservation>>.Success(conflicts);
        }

        public async Task<ResultT<IReadOnlyList<Availability>>> ReplaceIfValidForBuildingAsync(Building building, IReadOnlyList<AvailabilityModel> availabilityModels)
        {
            var availabilities = availabilityModels.Select(a => a.ToEntity(buildingId: building.Id)).ToList();

            var validationResult = await AreAvailabilitiesValid(availabilities);
            if (!validationResult.IsSuccess)
                return validationResult.Error;

            var conflictingRooms = await GetConflictingRoomsAsync(building.Id, availabilities);
            if (conflictingRooms.Any())
            {
                var models = conflictingRooms.Select(r => new ConflictingRoomModel(r.Id, r.Identifier)).ToList();
                return new ConflictError<ConflictingRoomModel>("Some rooms have availabilities that do not fit within the new building availabilities", models);
            }

            await availabilityRepository.ReplaceForBuildingAsync(building.Id, availabilities);
            return ResultT<IReadOnlyList<Availability>>.Success(availabilities);
        }
    }
}
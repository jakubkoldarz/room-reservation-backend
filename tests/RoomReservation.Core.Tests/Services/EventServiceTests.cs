using FluentAssertions;
using Moq;
using RoomReservation.Core.Entities;
using RoomReservation.Core.Enums;
using RoomReservation.Core.Interfaces;
using RoomReservation.Core.Models.Events;
using RoomReservation.Core.Models.Reservations;
using RoomReservation.Core.Results.Common;
using RoomReservation.Core.Services;
using RoomReservation.Core.Tests.TestHelpers;

namespace RoomReservation.Core.Tests.Services
{
    public class EventServiceTests
    {
        private readonly Mock<IEventRepository> _eventsMock = new();
        private readonly Mock<IAvailabilityRepository> _availabilitiesMock = new();
        private readonly Mock<IAvailabilityService> _availabilityServiceMock = new();
        private readonly Mock<IReservationService> _reservationServiceMock = new();
        private readonly Mock<IRoomRepository> _roomsMock = new();
        private readonly Mock<IUnitOfWork> _unitOfWorkMock = new();

        private readonly EventService _sut;

        private static readonly DateOnly Today = new(2030, 1, 15);
        private readonly Room _room = new() { Identifier = "101", RequiresApproval = false, Floor = 1, Capacity = 10 };

        public EventServiceTests()
        {
            _sut = new(_eventsMock.Object,
                       _availabilitiesMock.Object,
                       _availabilityServiceMock.Object,
                       _reservationServiceMock.Object,
                       _roomsMock.Object,
                       _unitOfWorkMock.Object,
                       new FixedTimeProvider());

            _roomsMock.Setup(x => x.GetByIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([_room]);
            _eventsMock.Setup(x => x.GetActiveByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([]);
            _availabilityServiceMock.Setup(x => x.GetConflictingReservationsForRoomsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlyList<Availability>>(), It.IsAny<IReadOnlyList<Event>>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
                                    .ReturnsAsync([]);
            _reservationServiceMock.Setup(x => x.BulkForceCancelAsync(It.IsAny<IReadOnlyList<Reservation>>(), It.IsAny<string?>(), It.IsAny<Guid?>()))
                                   .ReturnsAsync(Result.Success());
        }

        private static EventModel ClosedEvent(DateOnly start, DateOnly end) => new("Remont", start, end, true, null, null, EventPriority.Medium);

        private Event ExistingEvent(DateOnly start, DateOnly end) => new()
        {
            Name = "Istniejące",
            StartDate = start,
            EndDate = end,
            IsClosed = true,
            Rooms = [_room]
        };

        private Reservation ReservationOn(DateOnly date) => new()
        {
            RoomId = _room.Id,
            Date = date,
            StartTime = new TimeOnly(10, 0),
            EndTime = new TimeOnly(11, 0),
            Status = ReservationStatus.Approved
        };

        #region CreateAsync

        [Fact]
        public async Task CreateAsync_WhenRoomIsMissing_ReturnsNotFound()
        {
            var result = await _sut.CreateAsync([_room.Id, Guid.NewGuid()], ClosedEvent(Today.AddDays(1), Today.AddDays(2)));

            result.Error!.ErrorType.Should().Be(ErrorType.NotFound);
        }

        [Fact]
        public async Task CreateAsync_WhenClosedEventHasHours_ReturnsBadRequest()
        {
            var request = new EventModel("Remont", Today.AddDays(1), Today.AddDays(1), true, new TimeOnly(8, 0), new TimeOnly(10, 0), EventPriority.Medium);

            var result = await _sut.CreateAsync([_room.Id], request);

            result.Error!.ErrorType.Should().Be(ErrorType.BadRequest);
        }

        [Fact]
        public async Task CreateAsync_WhenOpenEventHasNoHours_ReturnsBadRequest()
        {
            var request = new EventModel("Dzień otwarty", Today.AddDays(1), Today.AddDays(1), false, null, null, EventPriority.Medium);

            var result = await _sut.CreateAsync([_room.Id], request);

            result.Error!.ErrorType.Should().Be(ErrorType.BadRequest);
        }

        [Fact]
        public async Task CreateAsync_WhenStartDateIsInThePast_ReturnsBadRequest()
        {
            var result = await _sut.CreateAsync([_room.Id], ClosedEvent(Today.AddDays(-1), Today.AddDays(1)));

            result.Error!.ErrorType.Should().Be(ErrorType.BadRequest);
        }

        [Fact]
        public async Task CreateAsync_WhenOverlapsExistingEvent_ReturnsConflictError()
        {
            _eventsMock.Setup(x => x.GetActiveByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
                       .ReturnsAsync([ExistingEvent(Today.AddDays(2), Today.AddDays(4))]);

            var result = await _sut.CreateAsync([_room.Id], ClosedEvent(Today.AddDays(3), Today.AddDays(5)));

            result.Error.Should().BeOfType<ConflictError<ConflictingEventModel>>();
            _eventsMock.Verify(x => x.Add(It.IsAny<Event>()), Times.Never);
        }

        [Fact]
        public async Task CreateAsync_WhenReservationsConflictAndNoForce_ReturnsConflictError()
        {
            _availabilityServiceMock.Setup(x => x.GetConflictingReservationsForRoomsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlyList<Availability>>(), It.IsAny<IReadOnlyList<Event>>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
                                    .ReturnsAsync([ReservationOn(Today.AddDays(1))]);

            var result = await _sut.CreateAsync([_room.Id], ClosedEvent(Today.AddDays(1), Today.AddDays(1)));

            result.Error.Should().BeOfType<ConflictError<ConflictingReservationModel>>();
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(), Times.Never);
        }

        [Fact]
        public async Task CreateAsync_WhenForced_AddsEventAndCancelsConflictingReservations()
        {
            IReadOnlyList<Reservation> conflicts = [ReservationOn(Today.AddDays(1))];
            _availabilityServiceMock.Setup(x => x.GetConflictingReservationsForRoomsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlyList<Availability>>(), It.IsAny<IReadOnlyList<Event>>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>())).ReturnsAsync(conflicts);

            var result = await _sut.CreateAsync([_room.Id], ClosedEvent(Today.AddDays(1), Today.AddDays(1)), force: true);

            result.IsSuccess.Should().BeTrue();
            _eventsMock.Verify(x => x.Add(result.Value!), Times.Once);
            _reservationServiceMock.Verify(x => x.BulkForceCancelAsync(conflicts, It.IsAny<string?>(), It.IsAny<Guid?>()), Times.Once);
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(), Times.Once);
        }

        #endregion
        #region GetConflictingEvents

        [Fact]
        public void GetConflictingEvents_IgnoresEventsInOtherRoomsAndExcludedEvent()
        {
            var otherRoom = new Room { Identifier = "202", RequiresApproval = false, Floor = 2, Capacity = 5 };
            var sameRoom = ExistingEvent(Today.AddDays(1), Today.AddDays(3));
            var excluded = ExistingEvent(Today.AddDays(1), Today.AddDays(3));
            var differentRoom = new Event { Name = "Inna sala", StartDate = Today.AddDays(1), EndDate = Today.AddDays(3), IsClosed = true, Rooms = [otherRoom] };

            var result = _sut.GetConflictingEvents([_room.Id], Today.AddDays(2), Today.AddDays(2), EventPriority.Medium, [sameRoom, excluded, differentRoom], excludeEventId: excluded.Id);

            result.Should().ContainSingle().Which.Should().BeSameAs(sameRoom);
        }

        [Fact]
        public void GetConflictingEvents_IgnoresEventsWithOtherPriority()
        {
            var medium = ExistingEvent(Today.AddDays(1), Today.AddDays(3));
            var high = ExistingEvent(Today.AddDays(1), Today.AddDays(3));
            high.Priority = EventPriority.High;

            var result = _sut.GetConflictingEvents([_room.Id], Today.AddDays(2), Today.AddDays(2), EventPriority.High, [medium, high]);

            result.Should().ContainSingle().Which.Should().BeSameAs(high);
        }

        [Fact]
        public async Task CreateAsync_WhenOverlapsEventWithOtherPriority_AddsEvent()
        {
            _eventsMock.Setup(x => x.GetActiveByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
                       .ReturnsAsync([ExistingEvent(Today.AddDays(2), Today.AddDays(4))]);
            var request = new EventModel("Remont", Today.AddDays(3), Today.AddDays(5), true, null, null, EventPriority.High);

            var result = await _sut.CreateAsync([_room.Id], request);

            result.IsSuccess.Should().BeTrue();
            result.Value!.Priority.Should().Be(EventPriority.High);
        }

        [Fact]
        public async Task CreateAsync_ChecksReservationsWithExistingEventsOnlyInEventDates()
        {
            var existing = ExistingEvent(Today.AddDays(10), Today.AddDays(12));
            _eventsMock.Setup(x => x.GetActiveByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([existing]);

            await _sut.CreateAsync([_room.Id], ClosedEvent(Today.AddDays(1), Today.AddDays(2)));

            _availabilityServiceMock.Verify(x => x.GetConflictingReservationsForRoomsAsync(
                It.IsAny<IReadOnlyList<Guid>>(),
                It.IsAny<IReadOnlyList<Availability>>(),
                It.Is<IReadOnlyList<Event>>(events => events.Count == 2 && events.Contains(existing)),
                Today.AddDays(1),
                Today.AddDays(2)), Times.Once);
        }

        #endregion
        #region DeleteAsync

        [Fact]
        public async Task DeleteAsync_WhenEventDoesNotExist_ReturnsNotFound()
        {
            _eventsMock.Setup(x => x.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync((Event?)null);

            var result = await _sut.DeleteAsync(Guid.NewGuid());

            result.Error!.ErrorType.Should().Be(ErrorType.NotFound);
        }

        [Fact]
        public async Task DeleteAsync_WhenEventHasEnded_ReturnsBadRequestAndDoesNotRemove()
        {
            var ev = ExistingEvent(Today.AddDays(-3), Today.AddDays(-1));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);

            var result = await _sut.DeleteAsync(ev.Id, force: true);

            result.Error!.ErrorType.Should().Be(ErrorType.BadRequest);
            _eventsMock.Verify(x => x.Remove(It.IsAny<Event>()), Times.Never);
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(), Times.Never);
        }

        [Fact]
        public async Task DeleteAsync_WhenEventIsOngoing_RemovesEvent()
        {
            var ev = ExistingEvent(Today.AddDays(-1), Today);
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);
            _availabilitiesMock.Setup(x => x.GetByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([]);

            var result = await _sut.DeleteAsync(ev.Id);

            result.IsSuccess.Should().BeTrue();
            _eventsMock.Verify(x => x.Remove(ev), Times.Once);
        }

        [Fact]
        public async Task DeleteAsync_WhenReservationsWouldConflictAndNoForce_ReturnsConflictError()
        {
            var ev = ExistingEvent(Today.AddDays(1), Today.AddDays(1));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);
            _availabilitiesMock.Setup(x => x.GetByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([]);
            _availabilityServiceMock.Setup(x => x.GetConflictingReservationsForRoomsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlyList<Availability>>(), It.IsAny<IReadOnlyList<Event>>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
                                    .ReturnsAsync([ReservationOn(Today.AddDays(1))]);

            var result = await _sut.DeleteAsync(ev.Id);

            result.Error.Should().BeOfType<ConflictError<ConflictingReservationModel>>();
            _eventsMock.Verify(x => x.Remove(It.IsAny<Event>()), Times.Never);
        }

        [Fact]
        public async Task DeleteAsync_WhenForced_RemovesEventAndSaves()
        {
            var ev = ExistingEvent(Today.AddDays(1), Today.AddDays(1));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);
            _availabilitiesMock.Setup(x => x.GetByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([]);
            _availabilityServiceMock.Setup(x => x.GetConflictingReservationsForRoomsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlyList<Availability>>(), It.IsAny<IReadOnlyList<Event>>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
                                    .ReturnsAsync([ReservationOn(Today.AddDays(1))]);

            var result = await _sut.DeleteAsync(ev.Id, force: true);

            result.IsSuccess.Should().BeTrue();
            _eventsMock.Verify(x => x.Remove(ev), Times.Once);
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(), Times.Once);
        }

        #endregion
        #region UpdateAsync

        [Fact]
        public async Task UpdateAsync_WhenDataIsValid_UpdatesEventAndSaves()
        {
            var ev = ExistingEvent(Today.AddDays(1), Today.AddDays(1));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);
            _eventsMock.Setup(x => x.GetActiveByRoomIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync([ev]);

            var request = new EventModel("Nowa nazwa", Today.AddDays(2), Today.AddDays(3), false, new TimeOnly(9, 0), new TimeOnly(12, 0), EventPriority.Medium);
            var result = await _sut.UpdateAsync(ev.Id, [_room.Id], request);

            result.IsSuccess.Should().BeTrue();
            ev.Name.Should().Be("Nowa nazwa");
            ev.IsClosed.Should().BeFalse();
            ev.StartTime.Should().Be(new TimeOnly(9, 0));
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(), Times.Once);
        }

        [Fact]
        public async Task UpdateAsync_WhenOngoingEventKeepsStartDate_AllowsPastStartDate()
        {
            var ev = ExistingEvent(Today.AddDays(-2), Today.AddDays(2));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);

            var result = await _sut.UpdateAsync(ev.Id, [_room.Id], ClosedEvent(Today.AddDays(-2), Today.AddDays(5)));

            result.IsSuccess.Should().BeTrue();
            ev.EndDate.Should().Be(Today.AddDays(5));
        }

        [Fact]
        public async Task UpdateAsync_WhenStartDateMovedToPast_ReturnsBadRequest()
        {
            var ev = ExistingEvent(Today.AddDays(1), Today.AddDays(2));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);

            var result = await _sut.UpdateAsync(ev.Id, [_room.Id], ClosedEvent(Today.AddDays(-1), Today.AddDays(2)));

            result.IsSuccess.Should().BeFalse();
            result.Error!.ErrorType.Should().Be(ErrorType.BadRequest);
        }

        [Fact]
        public async Task UpdateAsync_WhenRoomRemoved_ChecksOldAndNewRoomsWithCandidateEvent()
        {
            var removedRoom = new Room { Identifier = "202", RequiresApproval = false, Floor = 2, Capacity = 10 };
            var ev = ExistingEvent(Today.AddDays(1), Today.AddDays(2));
            ev.Rooms = [_room, removedRoom];
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);
            _availabilityServiceMock.Setup(x => x.GetConflictingReservationsForRoomsAsync(
                    It.Is<IReadOnlyList<Guid>>(ids => ids.Contains(_room.Id) && ids.Contains(removedRoom.Id)),
                    It.IsAny<IReadOnlyList<Availability>>(),
                    It.Is<IReadOnlyList<Event>>(events => events.Count == 1 && events[0].Rooms.Count == 1),
                    It.IsAny<DateOnly>(),
                    It.IsAny<DateOnly>()))
                .ReturnsAsync([ReservationOn(Today.AddDays(1))]);

            var result = await _sut.UpdateAsync(ev.Id, [_room.Id], ClosedEvent(Today.AddDays(1), Today.AddDays(2)));

            result.Error.Should().BeOfType<ConflictError<ConflictingReservationModel>>();
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(), Times.Never);
        }

        [Fact]
        public async Task UpdateAsync_ChecksReservationsInOldAndNewDates()
        {
            var ev = ExistingEvent(Today.AddDays(1), Today.AddDays(1));
            _eventsMock.Setup(x => x.GetByIdAsync(ev.Id)).ReturnsAsync(ev);

            await _sut.UpdateAsync(ev.Id, [_room.Id], ClosedEvent(Today.AddDays(4), Today.AddDays(6)));

            _availabilityServiceMock.Verify(x => x.GetConflictingReservationsForRoomsAsync(
                It.IsAny<IReadOnlyList<Guid>>(),
                It.IsAny<IReadOnlyList<Availability>>(),
                It.IsAny<IReadOnlyList<Event>>(),
                Today.AddDays(1),
                Today.AddDays(6)), Times.Once);
        }

        #endregion
    }
}

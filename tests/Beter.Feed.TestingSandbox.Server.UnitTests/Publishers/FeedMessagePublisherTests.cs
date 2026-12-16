using AutoFixture;
using Beter.Feed.TestingSandbox.Server.Publishers;
using Beter.Feed.TestingSandbox.Server.Services.Connections;
using Beter.Feed.TestingSandbox.Server.SignalR.Hubs;
using Beter.Feed.TestingSandbox.Models.GlobalEvents;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Publishers
{
    public class FeedMessagePublisherTests
    {
        private static readonly string GroupId = "testGroup";
        private static readonly string ConnectionId = "testConnection";
        private static readonly Fixture Fixture = new();

        public class TestModel
        {
        }

        public class TestHub : BaseHub<TestModel, IFeedHub<TestModel>>
        {
            public TestHub(IConnectionManager connectionManager, ILogger<BaseHub<TestModel, IFeedHub<TestModel>>> logger)
                : base(connectionManager, logger)
            {
            }
        }

        private readonly Mock<IFeedHub<TestModel>> _hub;
        private readonly Mock<IHubCallerClients<IFeedHub<TestModel>>> _hubClients;
        private readonly FeedMessagePublisher<TestHub, TestModel, IFeedHub<TestModel>> _publisher;

        public FeedMessagePublisherTests()
        {
            _hub = new Mock<IFeedHub<TestModel>>();
            var hubClients = _hubClients = new Mock<IHubCallerClients<IFeedHub<TestModel>>>();
            hubClients.Setup(m => m.Group(GroupId))
                .Returns(_hub.Object);
            hubClients.Setup(m => m.GroupExcept(GroupId, It.IsAny<IReadOnlyList<string>>()))
                .Returns(_hub.Object);
            hubClients.Setup(m => m.Client(ConnectionId))
                .Returns(_hub.Object);

            var hubContext = new Mock<IHubContext<TestHub, IFeedHub<TestModel>>>();
            hubContext.Setup(x => x.Clients)
                .Returns(hubClients.Object);

            var logger = new NullLogger<FeedMessagePublisher<TestHub, TestModel, IFeedHub<TestModel>>>();
            _publisher = new FeedMessagePublisher<TestHub, TestModel, IFeedHub<TestModel>>(hubContext.Object, logger);
        }

        [Fact]
        public async Task SystemGroupPublish_SendsSystemEventsToGroup()
        {
            // Arrange
            var items = Fixture.CreateMany<GlobalMessageModel>();

            // Act
            await _publisher.SystemGroupPublish(GroupId, items, CancellationToken.None);

            // Assert
            _hub.Verify(hub => hub.OnSystemEvent(items, CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task GroupPublish_SendsModelsToGroup()
        {
            // Arrange
            var models = Fixture.CreateMany<TestModel>();

            // Act
            await _publisher.GroupPublish(GroupId, models.ToArray(), CancellationToken.None);

            // Assert
            _hub.Verify(hub => hub.OnUpdate(models, CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task SendGroupRemoveSubscriptionsAsync_SendsRemoveSubscriptionsToGroup()
        {
            // Arrange
            var ids = Fixture.CreateMany<string>().ToArray();

            // Act
            await _publisher.SendGroupRemoveSubscriptionsAsync(GroupId, ids, CancellationToken.None);

            // Assert
            _hub.Verify(hub => hub.OnSubscriptionsRemove(ids, CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task SendGroupOnHeartbeatAsync_SendsHeartbeatToGroup_ExceptTheConnectionsNamed()
        {
            // Act
            await _publisher.SendGroupOnHeartbeatAsync(GroupId, new[] { "silent" }, CancellationToken.None);

            // Assert
            _hubClients.Verify(clients => clients.GroupExcept(GroupId, new[] { "silent" }), Times.Once);
            _hub.Verify(hub => hub.OnHeartbeat(
                It.IsAny<long>(), CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task ConnectionPublish_SendsModelsToTheOneConnection()
        {
            // Arrange
            var models = new[] { new TestModel() };

            // Act
            await _publisher.ConnectionPublish(ConnectionId, models, CancellationToken.None);

            // Assert
            _hub.Verify(hub => hub.OnUpdate(models, CancellationToken.None), Times.Once);
        }
    }
}

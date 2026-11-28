using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PrintSvc.Publisher;
using PrintSvc.Settings;
using RabbitMQ.Client;
using Stand.Contracts;

namespace PrintSvc.tests.Publisher;

public class ResultPublisherTests
{
    private static readonly Guid TestJobId = new("12345678-1234-1234-1234-123456789abc");

    [Fact]
    public async Task PublishAsync_DeclaresTopologyOnExchangeAndPublishesPersistentMessageWithCorrelationId()
    {
        var channel = CreateMockChannel();
        BasicProperties? capturedProps = null;

        channel
            .Setup(c => c.BasicPublishAsync(
                "photostand",
                "print.status",
                false,
                It.IsAny<BasicProperties>(),
                It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>((_, _, _, props, _, _) =>
                capturedProps = props)
            .Returns(ValueTask.CompletedTask);

        var publisher = new ResultPublisher(
            Options.Create(new BrokerSettings { Exchange = "photostand", ResultsQueue = "print.status" }),
            NullLogger<ResultPublisher>.Instance);

        var result = new PrintStatusMessage { JobId = TestJobId, Status = PrintStatusValues.Done, Printed = 2, Total = 2 };

        await publisher.PublishAsync(channel.Object, result, CancellationToken.None, "corr-42");

        Assert.NotNull(capturedProps);
        Assert.True(capturedProps.Persistent);
        Assert.Equal("application/json", capturedProps.ContentType);
        Assert.Equal("corr-42", capturedProps.CorrelationId);

        channel.Verify(c => c.ExchangeDeclareAsync("photostand", ExchangeType.Direct, true, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.QueueDeclareAsync("print.status", true, false, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.QueueBindAsync("print.status", "photostand", "print.status", null, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishAsync_ReDeclaresTopologyWhenChannelInstanceChanges()
    {
        var channel1 = CreateMockChannel();
        var channel2 = CreateMockChannel();

        var publisher = new ResultPublisher(
            Options.Create(new BrokerSettings { Exchange = "photostand", ResultsQueue = "print.status" }),
            NullLogger<ResultPublisher>.Instance);

        var result = new PrintStatusMessage { JobId = TestJobId, Status = PrintStatusValues.Printing, Printed = 1, Total = 2 };

        await publisher.PublishAsync(channel1.Object, result);
        await publisher.PublishAsync(channel1.Object, result);
        await publisher.PublishAsync(channel2.Object, result);

        channel1.Verify(c => c.QueueDeclareAsync("print.status", true, false, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel2.Verify(c => c.QueueDeclareAsync("print.status", true, false, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Mock<IChannel> CreateMockChannel()
    {
        var channel = new Mock<IChannel>();
        channel
            .Setup(c => c.ExchangeDeclareAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        channel
            .Setup(c => c.QueueDeclareAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueDeclareOk("print.status", 0, 0));
        channel
            .Setup(c => c.QueueBindAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        channel
            .Setup(c => c.BasicPublishAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        return channel;
    }
}

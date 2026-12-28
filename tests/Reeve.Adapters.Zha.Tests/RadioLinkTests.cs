using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Adapters.Zha.TestSupport;
using Xunit;

namespace Reeve.Adapters.Zha.Tests;

public sealed class RadioLinkTests : IAsyncLifetime
{
    private const string Started = """{"event":"started","coordinator":"00124b0000000001","kind":"znp","firmware":"1","channel":15,"formed":false}""";

    private const int TimersPerStart = 2;

    private readonly ChangeSignal _changed = new();
    private readonly CountingTime _time;
    private readonly CancellationTokenSource _stopping = new();
    private readonly FakeProcesses _processes;
    private readonly ConcurrentQueue<RadioEvent> _received = new();
    private readonly RadioLink _link;
    private Task _running = Task.CompletedTask;

    public RadioLinkTests()
    {
        _time = new CountingTime(_changed.Raise);
        _processes = new FakeProcesses(_changed.Raise);
        _link = new RadioLink(Options(), _processes, NullLogger<RadioLink>.Instance, _time);
    }

    private static ZhaAdapterOptions Options(string key = "00112233445566778899aabbccddeeff") => new() { SerialPort = "/dev/ttyUSB0", NetworkKey = key };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _running;
        _stopping.Dispose();
    }

    private void Run(RadioLink? link = null) => _running = (link ?? _link).RunAsync(message =>
    {
        _received.Enqueue(message);
        _changed.Raise();
    }, _changed.Raise, _stopping.Token);

    private async Task<FakeProcess> ProcessAsync(int number)
    {
        await _changed.UntilAsync(() => _processes.Started.Length >= number, $"start {number} of the radio");
        return _processes.Started[number - 1];
    }

    private Task StatusAsync(Func<RadioStatus, bool> expected) =>
        _changed.UntilAsync(() => _link.Status is { } status && expected(status), "the expected status");

    [Fact]
    public async Task A_crashing_radio_is_started_again_after_pauses_that_grow()
    {
        Run();
        var pause = RadioLink.InitialPause;
        for (var start = 1; start <= 4; start++)
        {
            (await ProcessAsync(start)).End();
            await _changed.UntilAsync(() => _time.Timers == TimersPerStart * start, "the pause");
            _time.Advance(pause - TimeSpan.FromMilliseconds(1));
            _processes.Started.Should().HaveCount(start, "the pause of {0} has not passed", pause);
            _time.Advance(TimeSpan.FromMilliseconds(1));
            pause *= 2;
        }
        await ProcessAsync(5);
    }

    [Fact]
    public async Task The_reason_the_radio_gives_is_the_reported_error()
    {
        Run();
        var process = await ProcessAsync(1);
        process.Say("""{"event":"failed","message":"The serial port cannot be opened."}""");
        process.End();

        await StatusAsync(status => status is { Ready: false, Error: "The serial port cannot be opened." });
    }

    [Fact]
    public async Task A_radio_that_never_starts_the_network_is_stopped()
    {
        Run();
        var process = await ProcessAsync(1);

        _time.Advance(RadioLink.StartTimeout);

        await StatusAsync(status => !status.Ready && status.Error!.Contains("did not start", StringComparison.Ordinal));
        await _changed.UntilAsync(() => process.Disposed, "the end of the process");
    }

    [Fact]
    public async Task Answers_reach_their_own_question_in_any_order()
    {
        Run();
        var process = await ProcessAsync(1);
        process.Say(Started);
        await StatusAsync(status => status.Ready);

        var first = _link.RequestAsync(new RadioRequest(0, "permit", Seconds: 60), CancellationToken.None);
        var second = _link.RequestAsync(new RadioRequest(0, "permit", Seconds: 0), CancellationToken.None);
        await _changed.UntilAsync(() => process.Written.Length == 2, "both requests");
        process.Say("""{"event":"response","id":2,"error":{"code":"invalid","message":"no"}}""");
        process.Say("""{"event":"response","id":1}""");

        (await first).Error.Should().BeNull();
        (await second).Error!.Code.Should().Be("invalid");
    }

    [Fact]
    public async Task A_question_fails_at_once_when_the_radio_ends()
    {
        Run();
        var process = await ProcessAsync(1);
        process.Say(Started);
        await StatusAsync(status => status.Ready);
        var unanswered = _link.RequestAsync(new RadioRequest(0, "permit", Seconds: 60), CancellationToken.None);
        await _changed.UntilAsync(() => process.Written.Length == 1, "the request");

        process.End();

        (await unanswered).Error!.Code.Should().Be(RadioLink.Unavailable);
        (await _link.RequestAsync(new RadioRequest(0, "permit", Seconds: 60), CancellationToken.None)).Error!.Code.Should().Be(RadioLink.Unavailable);
    }

    [Fact]
    public async Task A_confirmed_new_network_is_ordered_once_and_without_waiting_for_the_pause()
    {
        Run();
        var lost = await ProcessAsync(1);
        lost.Say("""{"event":"failed","message":"It is gone.","code":"network_lost"}""");
        lost.End();
        await _changed.UntilAsync(() => _time.Timers == TimersPerStart, "the pause");
        _link.Status.Should().Be(new RadioStatus(false, "It is gone.", "network_lost"));

        var refused = _link.StartNewNetworkAsync(CancellationToken.None);
        var second = await ProcessAsync(2);
        second.Say("""{"event":"failed","message":"Enter a new key.","code":"network_key"}""");
        second.End();
        (await refused).Should().Be("Enter a new key.");
        await _changed.UntilAsync(() => _time.Timers == TimersPerStart * 2, "the next pause");

        var accepted = _link.StartNewNetworkAsync(CancellationToken.None);
        (await ProcessAsync(3)).Say(Started);

        (await accepted).Should().BeNull();
        _processes.NewNetworks.Should().Equal(false, true, true);
        (await _link.StartNewNetworkAsync(CancellationToken.None)).Should().Contain("running", "a network that runs is not given up");
    }

    private async Task LoseNetworkAsync()
    {
        Run();
        var lost = await ProcessAsync(1);
        lost.Say("""{"event":"failed","message":"It is gone.","code":"network_lost"}""");
        lost.End();
        await _changed.UntilAsync(() => _time.Timers == TimersPerStart, "the pause");
    }

    private async Task NextStartIsOrdinaryAsync(int number)
    {
        _processes.Started[number - 2].End();
        await _changed.UntilAsync(() => _time.Timers == TimersPerStart * (number - 1), "the pause");
        _time.Advance(RadioLink.LongestPause);
        await ProcessAsync(number);
        _processes.NewNetworks.Last().Should().BeFalse();
    }

    [Fact]
    public async Task A_second_confirmation_shares_the_answer_of_the_first_and_orders_nothing_more()
    {
        await LoseNetworkAsync();
        var first = _link.StartNewNetworkAsync(CancellationToken.None);
        var ordered = await ProcessAsync(2);

        var second = _link.StartNewNetworkAsync(CancellationToken.None);
        ordered.Say(Started);

        (await first).Should().BeNull();
        (await second).Should().BeNull();
        await NextStartIsOrdinaryAsync(3);
    }

    [Fact]
    public async Task A_confirmation_during_an_ordinary_start_is_answered_when_the_network_comes_up()
    {
        await LoseNetworkAsync();
        _time.Advance(RadioLink.InitialPause);
        var ordinary = await ProcessAsync(2);

        var late = _link.StartNewNetworkAsync(CancellationToken.None);
        ordinary.Say(Started);

        (await late).Should().Contain("running");
        await NextStartIsOrdinaryAsync(3);
    }

    [Fact]
    public async Task The_log_names_the_channel_and_coordinator_of_a_network_that_is_up()
    {
        var logger = new RecordingLogger<RadioLink>();
        var link = new RadioLink(Options(), _processes, logger, _time);
        Run(link);
        (await ProcessAsync(1)).Say(Started);

        await _changed.UntilAsync(() => link.Status is { Ready: true }, "the network");

        logger.Entries.Should().Contain((LogLevel.Information, "Zigbee network up on channel 15, coordinator znp 1, formed False"));
    }

    [Fact]
    public async Task A_line_that_cannot_be_read_does_not_stop_the_radio()
    {
        Run();
        var process = await ProcessAsync(1);
        process.Say("not json");
        process.Say("""{"event":"somethingNew","value":1}""");
        process.Say(Started);

        await StatusAsync(status => status.Ready);
    }

    [Theory]
    [InlineData("")]
    [InlineData("00112233")]
    [InlineData("zz112233445566778899aabbccddeeff")]
    public async Task Without_a_usable_key_the_radio_is_never_started(string key)
    {
        var link = new RadioLink(Options(key), _processes, NullLogger<RadioLink>.Instance, _time);
        Run(link);
        await _running;

        _processes.Started.Should().BeEmpty();
        link.Status.Should().Match<RadioStatus>(status => !status.Ready && status.Error!.Contains("network key"));
        link.Status!.Error.Should().NotContain(key.Length > 0 ? key : "\0");
    }

    private sealed class FakeProcesses(Action changed) : IRadioProcessFactory
    {
        private readonly ConcurrentQueue<FakeProcess> _started = new();

        public FakeProcess[] Started => _started.ToArray();

        public ConcurrentQueue<bool> NewNetworks { get; } = new();

        public IRadioProcess Start(bool newNetwork)
        {
            NewNetworks.Enqueue(newNetwork);
            var process = new FakeProcess(changed);
            _started.Enqueue(process);
            changed();
            return process;
        }
    }

    private sealed class FakeProcess(Action changed) : IRadioProcess
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _written = new();
        private volatile bool _disposed;

        public ChannelReader<string> Lines => _lines.Reader;

        public string[] Written => _written.ToArray();

        public bool Disposed => _disposed;

        public void Say(string line) => _lines.Writer.TryWrite(line);

        public void End() => _lines.Writer.TryComplete();

        public Task WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            _written.Enqueue(line);
            changed();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            changed();
            return ValueTask.CompletedTask;
        }
    }
}

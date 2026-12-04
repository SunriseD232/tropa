using Tropa.Core.Model;
using Tropa.Core.Testing;
using static Tropa.Core.Tests.Parsing.ShareLinkTests;

namespace Tropa.Core.Tests.Testing;

/// <summary>Резервный сервер (ADR-075): выбор резерва и решение «пора переходить».</summary>
public sealed class FailoverTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static Profile Vless(string host, string name, string type = "tcp") =>
        Ok($"vless://{Uuid}@{host}:443?type={type}&security=reality&sni=ya.ru&pbk={Pbk}&sid=01&serviceName=s#{name}");

    private static Profile Hy2(string host, string name) => Ok($"hysteria2://pw@{host}:443?sni={host}#{name}");

    private static ServerTestResult R(int? delay, TimeSpan? age = null) =>
        new() { At = Now - (age ?? TimeSpan.FromMinutes(5)), TcpMs = delay is null ? null : 30, DelayMs = delay, SpeedMbps = delay is null ? null : 50, Error = delay is null ? "timeout" : null };

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Picks_fastest_on_another_network_and_the_same_host_last()
    {
        var active = Vless("1.2.3.4", "A");
        var sameHost = Vless("1.2.3.4", "A2");
        var sameNet = Vless("1.2.3.99", "Same /24");
        var other = Vless("5.6.7.8", "Other");
        var otherProto = Hy2("9.9.9.9", "Other proto");

        // Тот же /24 быстрее всех, но выбирается другая сеть; при равной сети — другой протокол.
        var pick = StandbyPicker.Pick(active, [(sameHost, R(10)), (sameNet, R(20)), (other, R(80)), (otherProto, R(120))], null, Now);
        Assert.Equal(otherProto.Id, pick?.Id);

        // Та же сеть лучше того же адреса; тот же адрес (relay с выходами на разных портах) — лучше, чем ничего (ADR-076),
        // даже если его проверка свежая, а у другой сети — старая.
        Assert.Equal(sameNet.Id, StandbyPicker.Pick(active, [(sameHost, R(10)), (sameNet, R(20))], null, Now)?.Id);
        Assert.Equal(other.Id, StandbyPicker.Pick(active, [(sameHost, R(10)), (other, R(20, TimeSpan.FromHours(5)))], null, Now)?.Id);
        Assert.Equal(sameHost.Id, StandbyPicker.Pick(active, [(sameHost, R(10)), (other, R(null))], null, Now)?.Id);
    }

    [Fact]
    public void Fresh_working_results_win_and_dead_or_untested_are_skipped()
    {
        var active = Vless("a.example.com", "A");
        var stale = Vless("b.example.net", "Stale");
        var fresh = Vless("c.example.org", "Fresh");
        var dead = Vless("d.example.io", "Dead");
        var untested = Vless("e.example.dev", "Untested");

        Assert.Equal(fresh.Id, StandbyPicker.Pick(active, [(stale, R(20, TimeSpan.FromHours(5))), (fresh, R(300)), (dead, R(null)), (untested, null)], null, Now)?.Id);
        // Свежих нет — берём старую проверку, лишь бы рабочую.
        Assert.Equal(stale.Id, StandbyPicker.Pick(active, [(stale, R(20, TimeSpan.FromHours(5))), (dead, R(null))], null, Now)?.Id);
        // Недавно не ответивший сервер в резерв не ставится.
        Assert.Equal(stale.Id, StandbyPicker.Pick(active, [(stale, R(20, TimeSpan.FromHours(5))), (fresh, R(300))], null, Now, new HashSet<Guid> { fresh.Id })?.Id);
    }

    [Fact]
    public void Pinned_server_is_taken_as_is_unless_it_is_the_active_one()
    {
        var active = Vless("1.2.3.4", "A");
        var pinned = Vless("1.2.3.4", "Pinned same host, untested");
        var other = Vless("5.6.7.8", "Other");
        Assert.Equal(pinned.Id, StandbyPicker.Pick(active, [(pinned, null), (other, R(50))], pinned.Id, Now)?.Id);
        Assert.Equal(other.Id, StandbyPicker.Pick(active, [(active, R(5)), (other, R(50))], active.Id, Now)?.Id);
    }

    [Theory]
    [InlineData("1.2.3.4", "1.2.3.0/24")]
    [InlineData("nl1.vpn.example.com.", "example.com")]
    [InlineData("example.com", "example.com")]
    public void Network_of_address(string address, string network) => Assert.Equal(network, StandbyPicker.Network(address));

    [Fact]
    public void Three_failures_in_a_row_mean_outage()
    {
        var p = new FailoverPolicy(FailoverMode.OnOutage, new Clock(Now));
        Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(null));
        Assert.Equal(FailoverPolicy.FastInterval, p.NextActiveDelay);
        Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(null));
        // Один удачный замер сбрасывает счёт.
        Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(100));
        Assert.Equal(FailoverPolicy.ActiveInterval, p.NextActiveDelay);
        Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(null));
        Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(null));
        Assert.Equal(FailoverVerdict.Outage, p.OnActiveProbe(null));
    }

    [Fact]
    public void Off_never_switches()
    {
        var p = new FailoverPolicy(FailoverMode.Off, new Clock(Now));
        for (var i = 0; i < 10; i++)
            Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(null));
    }

    [Fact]
    public void Sustained_lag_switches_only_in_lag_mode_and_only_to_a_faster_standby()
    {
        foreach (var mode in new[] { FailoverMode.OnOutage, FailoverMode.OnOutageOrLag })
        {
            var clock = new Clock(Now);
            var p = new FailoverPolicy(mode, clock);
            foreach (var ms in new[] { 100, 120, 110 })
                p.OnActiveProbe(ms);
            Assert.Equal(110, p.BaselineMs);

            p.OnStandbyProbe(150);
            var verdicts = Enumerable.Range(0, FailoverPolicy.LagProbes).Select(_ => p.OnActiveProbe(900)).ToList();
            Assert.All(verdicts.Take(FailoverPolicy.LagProbes - 1), v => Assert.Equal(FailoverVerdict.None, v));
            Assert.Equal(mode == FailoverMode.OnOutageOrLag ? FailoverVerdict.Lag : FailoverVerdict.None, verdicts[^1]);
        }

        // Резерв не быстрее — не переходим.
        var q = new FailoverPolicy(FailoverMode.OnOutageOrLag, new Clock(Now));
        foreach (var ms in new[] { 100, 100, 100 })
            q.OnActiveProbe(ms);
        q.OnStandbyProbe(800);
        Assert.DoesNotContain(FailoverVerdict.Lag, Enumerable.Range(0, 6).Select(_ => q.OnActiveProbe(900)));
    }

    [Fact]
    public void Small_slowdowns_are_not_lag()
    {
        var p = new FailoverPolicy(FailoverMode.OnOutageOrLag, new Clock(Now));
        foreach (var ms in new[] { 200, 200, 200 })
            p.OnActiveProbe(ms);
        p.OnStandbyProbe(50);
        // 450 мс: меньше и 3× (600), и +300 (500).
        Assert.DoesNotContain(FailoverVerdict.Lag, Enumerable.Range(0, 10).Select(_ => p.OnActiveProbe(450)));
    }

    [Fact]
    public void Lag_cooldown_and_switch_limit()
    {
        var clock = new Clock(Now);
        var p = new FailoverPolicy(FailoverMode.OnOutageOrLag, clock);

        FailoverVerdict LagAgain()
        {
            foreach (var ms in new[] { 100, 100, 100 })
                p.OnActiveProbe(ms);
            p.OnStandbyProbe(100);
            var v = FailoverVerdict.None;
            for (var i = 0; i < FailoverPolicy.LagProbes; i++)
                v = p.OnActiveProbe(1000);
            return v;
        }

        Assert.Equal(FailoverVerdict.Lag, LagAgain());
        Assert.True(p.TryRegisterSwitch());
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(FailoverVerdict.None, LagAgain());

        // Обрыв переключает и в паузе после перехода из-за пинга.
        for (var i = 0; i < FailoverPolicy.FailuresToSwitch - 1; i++)
            p.OnActiveProbe(null);
        Assert.Equal(FailoverVerdict.Outage, p.OnActiveProbe(null));
        Assert.True(p.TryRegisterSwitch());
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(p.TryRegisterSwitch());
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.False(p.TryRegisterSwitch());
        Assert.True(p.GaveUp);
        for (var i = 0; i < 5; i++)
            Assert.Equal(FailoverVerdict.None, p.OnActiveProbe(null));
    }

    [Fact]
    public void Suspect_makes_next_probe_fast()
    {
        var p = new FailoverPolicy(FailoverMode.OnOutage, new Clock(Now));
        Assert.Equal(FailoverPolicy.ActiveInterval, p.NextActiveDelay);
        p.Suspect();
        Assert.Equal(FailoverPolicy.FastInterval, p.NextActiveDelay);
        p.OnActiveProbe(100);
        Assert.Equal(FailoverPolicy.ActiveInterval, p.NextActiveDelay);
    }
}

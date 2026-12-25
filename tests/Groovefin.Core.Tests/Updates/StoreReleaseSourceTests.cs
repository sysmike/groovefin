using Groovefin.Core.Notifications;
using Groovefin.Core.Tests.TestDoubles;
using Groovefin.Core.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Groovefin.Core.Tests.Updates;

public sealed class StoreReleaseSourceTests
{
    [Fact]
    public async Task A_copy_from_the_Store_is_never_told_about_a_GitHub_release()
    {
        var notifications = Substitute.For<INotificationService>();
        using var checker = new UpdateChecker(
            new StoreReleaseSource(),
            new AppVersion("0.9.0", null),
            new InMemorySettingsService(),
            new FakeNetworkStatus(),
            notifications,
            TestStrings.Keys(),
            new ImmediateDispatcher(),
            new FakeTimeProvider(),
            NullLogger<UpdateChecker>.Instance);

        (await checker.CheckAsync(cancellationToken: TestContext.Current.CancellationToken)).Should().Be(UpdateCheckResult.UpToDate);

        checker.Available.Should().BeNull();
        notifications.DidNotReceiveWithAnyArgs().Show(default!);
    }
}

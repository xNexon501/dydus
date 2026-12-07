namespace Dydus.Core.Tests;

// WHY one test: the runner is process-wide, and a second test changing it could run in parallel.
public class UserProfileTests
{
    [Fact]
    public void Run_GoesThroughTheRunner_ReturnsTheResult_RunnerCanRefuse()
    {
        int calls = 0;
        try
        {
            UserProfile.UseRunner(work =>
            {
                calls++;
                work();
            });

            Assert.Equal(42, UserProfile.Run(() => 42));
            bool ran = false;
            UserProfile.Run(() => ran = true);
            Assert.True(ran);
            Assert.Equal(2, calls);

            UserProfile.UseRunner(_ => throw new UnauthorizedAccessException("no shell"));
            bool refusedRan = false;
            Assert.Throws<UnauthorizedAccessException>(() => UserProfile.Run(() => refusedRan = true));
            Assert.False(refusedRan);
        }
        finally
        {
            UserProfile.UseRunner(work => work());
        }
    }
}

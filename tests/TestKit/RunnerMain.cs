internal static class TestKitEntry
{
    public static int Main(string[] args) => Xunit.TestRunner.Run(typeof(TestKitEntry).Assembly, args);
}

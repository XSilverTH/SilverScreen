using SilverScreen.Core.Common;

namespace SilverScreen.Tests.Common;

public sealed class NativeMemoryTrimmerTests
{
    [Fact]
    public void ConfigureAndTrim_DoNotThrow()
    {
        NativeMemoryTrimmer.ConfigureNativeAllocator();
        NativeMemoryTrimmer.TrimNow(collectManaged: false);
        NativeMemoryTrimmer.RequestTrim(collectManaged: false, force: false);
    }
}

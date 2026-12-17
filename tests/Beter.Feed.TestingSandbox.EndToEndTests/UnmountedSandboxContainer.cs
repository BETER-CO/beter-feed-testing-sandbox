namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// One container of the image under test, started without a mount at <c>/output</c> and as
/// the user of the image: <c>docker run -p &lt;port&gt;:51858 &lt;image&gt;</c>. The runs write
/// to the <c>/output</c> the image carries.
/// </summary>
public sealed class UnmountedSandboxContainer : SandboxContainer
{
    protected override bool MountsOutput => false;
}

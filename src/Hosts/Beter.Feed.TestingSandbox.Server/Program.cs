using Beter.Feed.TestingSandbox.Hosting;
using Beter.Feed.TestingSandbox.Server.Cases;

namespace Beter.Feed.TestingSandbox.Server;

public class Program
{
    public static void Main(string[] args)
    {
        // `catalogue <cases directory> <output file>` writes the case catalogue and starts no host.
        if (CatalogueDocument.IsCommand(args))
        {
            Environment.ExitCode = CatalogueDocument.Run(args, Console.Out, Console.Error);
            return;
        }

        HostStarter.Start<Startup>(args, "feed-testing-sandbox", "server");
    }
}

using Msmt.Gateway;
using Msmt.Gateway.Certificates;

// generate-certs [directory] [--force] [--revoke <node>]...
if (args.Length > 0 && args[0] == "generate-certs")
{
    // Default: <repo>/certs, where appsettings.NodeA/NodeB.json look ("../../certs" from the project directory,
    // which is the working directory under `dotnet run --project src/Msmt.Gateway`).
    string directory = Path.Combine("..", "..", "certs");
    bool force = false;
    List<string> revoke = [];
    for (int i = 1; i < args.Length; i++)
    {
        if (args[i] == "--force")
        {
            force = true;
        }
        else if (args[i] == "--revoke" && i + 1 < args.Length)
        {
            revoke.Add(args[++i]);
        }
        else if (!args[i].StartsWith("--", StringComparison.Ordinal))
        {
            directory = args[i];
        }
    }

    DevCertificateGenerator.Generate(directory, ["node-a", "node-b"], force, revoke);
    Console.WriteLine($"Demo certificates and CRL written to {Path.GetFullPath(directory)}");
    return 0;
}

GatewayApp.Create(args).Run();
return 0;

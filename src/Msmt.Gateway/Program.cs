using Msmt.Gateway;
using Msmt.Gateway.Certificates;

if (args.Length > 0 && args[0] == "generate-certs")
{
    string directory = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "certs";
    DevCertificateGenerator.Generate(directory, ["node-a", "node-b"], force: args.Contains("--force"));
    Console.WriteLine($"Demo certificates written to {Path.GetFullPath(directory)}");
    return 0;
}

GatewayApp.Create(args).Run();
return 0;

using System.Runtime.CompilerServices;
using System.Text;
using ParquetService;
using ParquetService.Api;
using ParquetService.Convert;

try
{
    using var telemetry = args is ["api" or "worker" or "housekeeper"] ? Telemetry.Start(args[0]) : null;
    switch (args)
    {
        case ["admin", ..]: return await Admin.RunAsync(args[1..]);
        case ["convert", ..]: return Command.Run(args[1..]);
        case ["worker" or "housekeeper"]: return await Messaging.RunAsync(args[0]);
        case ["api"]: await Endpoints.RunAsync(); break;
        case ["migrate", ..]: await Migrate.RunAsync(args[1..]); break;
        case ["healthcheck"]:
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) })
                return await client.GetStringAsync(new Uri("http://127.0.0.1:8000/healthz")) == "\"ok\"" ? 0 : 1;
        default:
            Console.Error.WriteLine("usage: parquet-service {api|worker|housekeeper|admin|migrate|convert|healthcheck} [args]");
            return 1;
    }
    return 0;
}
catch (Db.DatabaseOptionException error)
{
    if (args is ["api" or "worker" or "housekeeper"]) Log.Write(message: error.Message);
    else Console.Error.WriteLine(error.Message);
    return 1;
}
catch (Exception error)
{
    if (args is ["api" or "worker" or "housekeeper"]) Log.Write();
    else Console.Error.WriteLine(error.GetType().Name);
    return 1;
}

internal static class Startup
{
    [ModuleInitializer]
    internal static void RegisterEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
}

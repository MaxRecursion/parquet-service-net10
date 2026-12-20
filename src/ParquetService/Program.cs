using System.Runtime.CompilerServices;
using System.Text;
using ParquetService.Convert;

if (args is ["convert", ..])
    return Command.Run(args[1..]);

Console.Error.WriteLine(Command.Usage);
return 2;

internal static class Startup
{
    [ModuleInitializer]
    internal static void RegisterEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
}

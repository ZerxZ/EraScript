using System.Text;
using EraScript.Cli;

Console.OutputEncoding = Encoding.UTF8;
return await EraCliRunner.RunAsync(args, Console.Out, Console.Error);

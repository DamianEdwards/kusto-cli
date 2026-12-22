using System.CommandLine;
using Kusto.Cli;

var rootCommand = CommandFactory.CreateRootCommand();
var configuration = new ParserConfiguration();
var parseResult = rootCommand.Parse(args, configuration);
using var telemetry = CliTelemetry.Start(parseResult);
CliTelemetry.Current = telemetry;
var exitCode = await parseResult.InvokeAsync();
telemetry.SetExitCode(exitCode);
return exitCode;

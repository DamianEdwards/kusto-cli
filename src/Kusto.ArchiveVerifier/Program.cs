using Kusto.Cli;

if (args.Length != 4 || !args[3].StartsWith("refs/tags/", StringComparison.Ordinal) || args[3].Length == 10)
{
    Console.Error.WriteLine("Usage: kusto-archive-verifier <archive> <bundle> <owner/repo> <refs/tags/tag>");
    return 1;
}

try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    await ReleaseArchiveAttestation.VerifyAsync(args[0], args[2], args[3], args[1], timeout.Token);
    return 0;
}
catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Archive attestation verification timed out.");
    return 1;
}

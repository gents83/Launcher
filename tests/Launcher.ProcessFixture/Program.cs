using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

return await RunFixtureAsync(args);

static async Task<int> RunFixtureAsync(string[] arguments)
{
    if (arguments.Length == 0)
    {
        return 2;
    }

    if (arguments.Length == 4
        && arguments[0] == "--health-pipe"
        && arguments[2] == "--health-nonce")
    {
        return await RunHealthFixtureAsync(arguments[1], arguments[3]);
    }

    switch (arguments[0])
    {
        case "p4-login-fixture":
            if (arguments.Length < 4)
            {
                return 2;
            }

            var rawInput = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(rawInput);
            var standardInput = Encoding.UTF8.GetString(rawInput.ToArray());
            var loginCapture = new
            {
                Arguments = arguments.Skip(4).ToArray(),
                StandardInput = standardInput,
                StandardInputBase64 = Convert.ToBase64String(rawInput.ToArray()),
                ProcessId = Environment.ProcessId
            };
            await PublishCaptureFileAsync(arguments[1], JsonSerializer.Serialize(loginCapture));
            Console.Out.WriteLine("fixture stdout");
            Console.Error.WriteLine("fixture stderr");
            await Task.Delay(int.Parse(arguments[3], CultureInfo.InvariantCulture));
            return int.Parse(arguments[2], CultureInfo.InvariantCulture);

        case "capture":
            if (arguments.Length < 4)
            {
                return 2;
            }

            var capture = new
            {
                Arguments = arguments,
                WorkingDirectory = Directory.GetCurrentDirectory()
            };
            await PublishCaptureFileAsync(arguments[1], JsonSerializer.Serialize(capture));
            await Task.Delay(int.Parse(arguments[2], CultureInfo.InvariantCulture));
            return 0;

        case "capture-environment":
            if (arguments.Length != 3)
            {
                return 2;
            }

            var environmentCapture = new
            {
                Arguments = arguments,
                WorkingDirectory = Directory.GetCurrentDirectory(),
                EnvironmentValue = Environment.GetEnvironmentVariable(arguments[2])
            };
            await PublishCaptureFileAsync(arguments[1], JsonSerializer.Serialize(environmentCapture));
            return 0;

        case "spawn-child":
            if (arguments.Length != 4)
            {
                return 2;
            }

            var childStartInfo = new ProcessStartInfo(Environment.ProcessPath ??
                throw new InvalidOperationException("The fixture process path is unavailable."))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            };
            childStartInfo.ArgumentList.Add("sleep");
            childStartInfo.ArgumentList.Add(arguments[2]);

            using (var childProcess = Process.Start(childStartInfo) ??
                throw new InvalidOperationException("The fixture child process could not be started."))
            {
                await File.WriteAllTextAsync(
                    arguments[1],
                    childProcess.Id.ToString(CultureInfo.InvariantCulture));
            }

            return int.Parse(arguments[3], CultureInfo.InvariantCulture);

        case "write-output":
            if (arguments.Length != 4)
            {
                return 2;
            }

            Console.Out.WriteLine(arguments[1]);
            Console.Error.WriteLine(arguments[2]);
            return int.Parse(arguments[3], CultureInfo.InvariantCulture);

        case "write-output-in-parts":
            if (arguments.Length != 3)
            {
                return 2;
            }

            Console.Out.WriteLine("first stdout line");
            Console.Error.WriteLine("first stderr line");
            await Task.Delay(int.Parse(arguments[1], CultureInfo.InvariantCulture));
            Console.Out.WriteLine("second stdout line");
            Console.Error.WriteLine("second stderr line");
            return int.Parse(arguments[2], CultureInfo.InvariantCulture);

        case "write-fragmented-output":
            if (arguments.Length != 3)
            {
                return 2;
            }

            Console.Out.Write("password=");
            await Task.Delay(int.Parse(arguments[1], CultureInfo.InvariantCulture));
            Console.Out.WriteLine("fixture-secret");
            return int.Parse(arguments[2], CultureInfo.InvariantCulture);

        case "spawn-child-inherit-output":
            if (arguments.Length != 4)
            {
                return 2;
            }

            var inheritedChildStartInfo = new ProcessStartInfo(Environment.ProcessPath ??
                throw new InvalidOperationException("The fixture process path is unavailable."))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            inheritedChildStartInfo.ArgumentList.Add("sleep");
            inheritedChildStartInfo.ArgumentList.Add(arguments[2]);

            using (var inheritedChild = Process.Start(inheritedChildStartInfo) ??
                throw new InvalidOperationException("The inherited-handle fixture child could not be started."))
            {
                await PublishCaptureFileAsync(
                    arguments[1],
                    inheritedChild.Id.ToString(CultureInfo.InvariantCulture));
            }

            return int.Parse(arguments[3], CultureInfo.InvariantCulture);

        case "write-large-output":
            if (arguments.Length != 3)
            {
                return 2;
            }

            Console.Out.WriteLine(new string('x', int.Parse(arguments[1], CultureInfo.InvariantCulture)));
            return int.Parse(arguments[2], CultureInfo.InvariantCulture);

        case "sleep":
            if (arguments.Length != 2)
            {
                return 2;
            }

            await Task.Delay(int.Parse(arguments[1], CultureInfo.InvariantCulture));
            return 0;

        default:
            return 2;
    }
}

static async Task PublishCaptureFileAsync(string path, string contents)
{
    var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
    try
    {
        await File.WriteAllTextAsync(temporaryPath, contents);
        File.Move(temporaryPath, path, overwrite: true);
    }
    finally
    {
        if (File.Exists(temporaryPath))
            File.Delete(temporaryPath);
    }
}

static async Task<int> RunHealthFixtureAsync(string pipeName, string nonce)
{
    if (nonce.All(static character => character == '0'))
    {
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }

    var acknowledgement = nonce.All(static character => character == 'f')
        ? new string('e', nonce.Length)
        : nonce;
    using var pipe = new NamedPipeClientStream(
        ".",
        pipeName,
        PipeDirection.Out,
        PipeOptions.Asynchronous);
    await pipe.ConnectAsync(5_000);
    await using var writer = new StreamWriter(
        pipe,
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        bufferSize: 128,
        leaveOpen: true);
    writer.NewLine = "\n";
    await writer.WriteLineAsync(acknowledgement);
    await writer.FlushAsync();
    await Task.Delay(500);
    return 0;
}

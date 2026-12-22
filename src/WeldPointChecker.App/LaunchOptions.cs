namespace WeldPointChecker.App;

public sealed class LaunchOptions
{
    public string? InputPath { get; private set; }
    public string? OutputDirectory { get; private set; }
    public string? StatePath { get; private set; }
    public string? WorkspacePath { get; set; }
    public string? LineName { get; private set; }

    public static LaunchOptions Parse(string[] args)
    {
        var options = new LaunchOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? NextValue()
            {
                if (i + 1 >= args.Length) return null;
                return args[++i];
            }

            switch (arg.ToLowerInvariant())
            {
                case "--output":
                case "--output-dir":
                    options.OutputDirectory = NextValue();
                    break;
                case "--state":
                    options.StatePath = NextValue();
                    break;
                case "--line-name":
                    options.LineName = NextValue();
                    break;
                case "--workspace":
                case "--factory":
                    options.WorkspacePath = NextValue();
                    break;
                default:
                    if (arg.StartsWith("--output=", StringComparison.OrdinalIgnoreCase))
                        options.OutputDirectory = arg[(arg.IndexOf('=') + 1)..];
                    else if (arg.StartsWith("--state=", StringComparison.OrdinalIgnoreCase))
                        options.StatePath = arg[(arg.IndexOf('=') + 1)..];
                    else if (arg.StartsWith("--workspace=", StringComparison.OrdinalIgnoreCase))
                        options.WorkspacePath = arg[(arg.IndexOf('=') + 1)..];
                    else if (arg.StartsWith("--factory=", StringComparison.OrdinalIgnoreCase))
                        options.WorkspacePath = arg[(arg.IndexOf('=') + 1)..];
                    else if (arg.StartsWith("--line-name=", StringComparison.OrdinalIgnoreCase))
                        options.LineName = arg[(arg.IndexOf('=') + 1)..];
                    else if (!arg.StartsWith("--", StringComparison.Ordinal) && options.InputPath is null)
                        options.InputPath = arg;
                    break;
            }
        }
        return options;
    }
}

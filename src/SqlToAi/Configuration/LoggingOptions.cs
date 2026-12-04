namespace SqlToAi.Configuration;

public sealed class LoggingOptions
{
    public string Directory { get; set; } = "log";

    public FileLogSinkOptions AppLog { get; set; } = new()
    {
        Level = "Information",
        RollingInterval = "Day",
        RetainedFileCount = 30
    };

    public FileLogSinkOptions ErrorLog { get; set; } = new()
    {
        Level = "Warning",
        RollingInterval = "Day",
        RetainedFileCount = 90
    };

    public string GetAbsoluteRoot() =>
        Path.IsPathFullyQualified(Directory) ? Directory : Path.GetFullPath(Directory, UserConfiguration.ResolveRoot());
}

public sealed class FileLogSinkOptions
{
    public bool Enabled { get; set; } = true;

    public string Level { get; set; } = "Information";

    public string RollingInterval { get; set; } = "Day";

    public int RetainedFileCount { get; set; } = 30;
}

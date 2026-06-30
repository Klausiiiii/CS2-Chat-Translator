namespace CS2ChatTranslator.Models;

public sealed class AppConfig
{
    public string TargetLanguage { get; set; } = "en";
    public string ConsoleLogPath { get; set; } = "";
    public int BackfillMessageCount { get; set; } = 30;
}

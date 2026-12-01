using System.Security.Cryptography;
using System.Text;
using RimWise.Integration.Configuration;

namespace RimWise.Integration.AI;

/// <summary>Stores only a fixed lesson after a corrected plan passes the game test. No prompts, logs, or credentials.</summary>
internal static class AiVerifiedCorrectionMemory
{
    private sealed record ScopeLesson(string Scope, int LessonVersion);
    private sealed record Store(int Schema, ScopeLesson[] Lessons);
    private static readonly object Sync = new();
    private const int CurrentLesson = 1;

    private static string Scope(AiSettings settings)
    {
        var normalized = settings.Normalize();
        var value = normalized.Provider + "\n" + normalized.Endpoint.Trim().TrimEnd('/').ToLowerInvariant()
            + "\n" + normalized.Model.Trim().ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    internal static bool HasLesson(string directory, AiSettings settings)
    {
        lock (Sync)
        {
            try
            {
                var file = new AppJsonFile<Store>(directory, "ai-verified-correction-memory", 16 * 1024, false);
                var saved = file.Load();
                return saved is { Schema: 1, Lessons.Length: <= 32 }
                    && saved.Lessons.Any(x => x.Scope == Scope(settings) && x.LessonVersion == CurrentLesson);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { return false; }
        }
    }

    internal static bool Record(string directory, AiSettings settings)
    {
        lock (Sync)
        {
            try
            {
                var file = new AppJsonFile<Store>(directory, "ai-verified-correction-memory", 16 * 1024, false);
                var saved = file.Load() ?? new Store(1, []);
                if (saved.Schema != 1 || saved.Lessons.Length > 32) return false;
                var scope = Scope(settings);
                var lessons = saved.Lessons.Where(x => x.Scope != scope).Append(new ScopeLesson(scope, CurrentLesson))
                    .TakeLast(32).ToArray();
                file.Save(new Store(1, lessons));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { return false; }
        }
    }
}

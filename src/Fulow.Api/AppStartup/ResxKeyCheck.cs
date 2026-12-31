using Fulow.Application;
using Fulow.Domain.Enums;
using Milvasoft.Localization.Resx.MissingKeys;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;

namespace Fulow.Api.AppStartup;

/// <summary>
/// Runs <see cref="MissingResxKeyFinder"/> with the key sources of this application.
/// </summary>
public static class ResxKeyCheck
{
    private const string _globalPrefix = "Global.";
    private const string _permissionGroupPrefix = "PG.";
    private static readonly string[] _activityVerbs = ["Create", "Update", "Delete"];

    /// <summary>
    /// Finds missing keys in .resx files and prints them to the console.
    /// </summary>
    /// <remarks>
    /// A development-time convenience, called before the host is built. It must never throw: anything escaping
    /// here kills the entry point before an <c>IHost</c> exists, which surfaces as the unhelpful
    /// "The entry point exited without ever building an IHost" and takes the whole application - or the whole
    /// integration test suite - down with it.
    /// <para>
    /// The paths are resolved from the current working directory, which is the API project only when it is run
    /// directly. Under a test host it points somewhere else entirely, so the folders legitimately do not exist.
    /// </para>
    /// </remarks>
    public static async Task PrintMissingKeysAsync()
    {
#if !DEBUG
        await Task.CompletedTask;
#else
        var apiFolderPath = Directory.GetCurrentDirectory();
        var sourceFolderPath = Directory.GetParent(apiFolderPath)?.FullName;

        if (string.IsNullOrWhiteSpace(sourceFolderPath) || !Directory.Exists(GetResourcesFolderPath(apiFolderPath)))
            return;

        try
        {
            PrintToConsole(await FindMissingKeysAsync(apiFolderPath, sourceFolderPath));
        }
        catch (Exception ex)
        {
            // Report and carry on. A broken resx check is never a reason to stop the application starting.
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"Resx key check skipped: {ex.Message}");
            Console.ResetColor();
        }
#endif
    }

    /// <summary>
    /// Finds the keys that the application uses but are missing from the resx files of a culture. Every culture is checked on its own.
    /// </summary>
    /// <param name="apiFolderPath">Folder of the API project, which contains the resx files.</param>
    /// <param name="sourceFolderPath">Folder whose source code is scanned for keys.</param>
    /// <returns>Missing keys. Empty when nothing is missing.</returns>
    public static Task<IReadOnlyList<MissingResxKey>> FindMissingKeysAsync(string apiFolderPath, string sourceFolderPath)
        => MissingResxKeyFinder.FindAsync(new MissingResxKeyOptions
        {
            ResourcesFolderPath = GetResourcesFolderPath(apiFolderPath),
            SourceFolderPath = sourceFolderPath,
            KeyConstantTypes = [typeof(MessageKey)],
            EnumAssemblies = [ApplicationAssembly.Assembly, DomainAssembly.Assembly],
            EnumFilter = enumType => enumType != typeof(UserActivity),
            AdditionalKeys = [.. Enum.GetNames<UserActivity>().Select(UserActivityResxKey), .. GetPermissionGroupKeys(), .. GetEntityKeys()]
        });

    /// <summary>
    /// The resx key the activity log reads for the label of <paramref name="activityName"/>. The activity log labels Create/Update/Delete
    /// activities as "{0} ekleme" with Global.{Entity}, and every other activity by its own name (see GetActivityLogListQueryHandler.GetActivityDescription).
    /// </summary>
    public static string UserActivityResxKey(string activityName)
    {
        var verb = _activityVerbs.FirstOrDefault(v => activityName.StartsWith(v, StringComparison.Ordinal));

        return verb == null ? activityName : $"{_globalPrefix}{activityName[verb.Length..]}";
    }

    private static string GetResourcesFolderPath(string apiFolderPath)
        => Path.Combine(apiFolderPath, GlobalConstant.LocalizationResourcesFolderName, GlobalConstant.ResourcesFolderName);

    private static IEnumerable<string> GetPermissionGroupKeys()
        => typeof(PermissionCatalog).GetNestedTypes()
                                    .Where(t => t.IsClass)
                                    .Select(t => $"{_permissionGroupPrefix}{t.Name}");

    private static IEnumerable<string> GetEntityKeys()
        => DomainAssembly.Assembly.GetExportedTypes()
                                  .Where(t => t.IsClass && !t.IsAbstract && t.GetCustomAttribute<TableAttribute>() != null)
                                  .Select(t => $"{_globalPrefix}{t.Name}");

#if DEBUG
    private static void PrintToConsole(IReadOnlyList<MissingResxKey> missingKeys)
    {
        if (missingKeys.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("(Milva Framework Info) No missing resx keys found. All good!");
            Console.ResetColor();
            Console.WriteLine();

            return;
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("(Milva Framework Warning) Missing resx keys! The following key values were not found in the resx files:");

        foreach (var missingKeysInCulture in missingKeys.GroupBy(missingKey => missingKey.Culture))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"{missingKeysInCulture.Key} ({missingKeysInCulture.Count()}):");
            Console.ForegroundColor = ConsoleColor.Red;

            foreach (var missingKey in missingKeysInCulture)
                Console.WriteLine($"  {missingKey.Key}");
        }

        Console.ResetColor();
        Console.WriteLine();
    }
#endif
}

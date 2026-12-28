using System.Collections.Immutable;
using System.Text.Json;
using Altinn.App.Core.Models;
using Altinn.App.Core.Models.Layout;
using Altinn.App.Core.Models.Layout.Components;
using Altinn.Platform.Storage.Interface.Models;

namespace Altinn.App.Core.Internal.App;

/// <summary>
/// Parses the layouts in <c>ui/</c> once per <see cref="AppFiles"/> snapshot. The parsed layouts cannot change, so
/// every request shares them.
/// </summary>
internal static class LayoutParser
{
    private static readonly JsonSerializerOptions _jsonSerializerOptions = AppFileJson.CreateSerializerOptions(
        new() { PropertyNameCaseInsensitive = true }
    );

    /// <summary>
    /// Parses every folder in <c>ui/</c> that has a <c>Settings.json</c>, in folder order.
    /// </summary>
    /// <remarks>
    /// The default data type of a folder must be in <c>config/applicationmetadata.json</c> as it is in the files, not
    /// as an app's own <see cref="IAppMetadata"/> may change it: Storage reads the same file, so the data types cannot
    /// change at runtime.
    /// </remarks>
    /// <param name="files">The snapshot</param>
    /// <param name="problems">Where a file that cannot be parsed is reported</param>
    /// <returns>The folders that could be parsed</returns>
    public static ImmutableArray<UiFolderComponent> Parse(AppFiles files, AppFileProblems problems)
    {
        var folders = ImmutableArray.CreateBuilder<UiFolderComponent>();
        IReadOnlyList<DataType>? dataTypes = null;
        foreach (var folderId in files.Ui.GetFolderIds())
        {
            if (files.Ui.GetFolder(folderId) is not { Settings: { } settingsBytes } folderFiles)
            {
                continue;
            }

            // Read only when a folder needs it, so a snapshot without layouts doesn't depend on the file
            if (dataTypes is null)
            {
                try
                {
                    dataTypes = ApplicationMetadataParser.Parse(files).DataTypes;
                }
                catch (ApplicationConfigException e)
                {
                    problems.Error("config/applicationmetadata.json", e.Message);
                    return [];
                }
            }

            if (ParseFolder(folderId, folderFiles, settingsBytes, dataTypes, problems) is { } folder)
            {
                folders.Add(folder);
            }
        }

        return folders.ToImmutable();
    }

    private static UiFolderComponent? ParseFolder(
        string folderId,
        UiFolderFiles folderFiles,
        ReadOnlyMemory<byte> settingsBytes,
        IReadOnlyList<DataType> dataTypes,
        AppFileProblems problems
    )
    {
        var settingsPath = $"ui/{folderId}/Settings.json";
        LayoutSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<LayoutSettings>(settingsBytes.Span, _jsonSerializerOptions);
        }
        catch (JsonException e)
        {
            problems.Error(settingsPath, e.Message);
            return null;
        }

        var simplePageOrder = settings?.Pages?.Order;
        var groupPageOrder = settings?.Pages?.Groups?.SelectMany(g => g.Order).ToList();
        if (simplePageOrder is not null && groupPageOrder is not null)
        {
            problems.Error(settingsPath, "Both pages.order and pages.groups are set.");
            return null;
        }
        if ((simplePageOrder ?? groupPageOrder) is not { } order)
        {
            problems.Error(settingsPath, "Neither pages.order nor pages.groups is set.");
            return null;
        }

        // The frontend reads defaultDataType as it is written, so it must name a data type. Without one, the
        // first data type with app logic.
        DataType? defaultDataType;
        if (settings?.DefaultDataType is { } defaultDataTypeId)
        {
            defaultDataType = dataTypes.FirstOrDefault(d => d.Id == defaultDataTypeId);
            if (defaultDataType is null)
            {
                var sameIgnoringCase = dataTypes.FirstOrDefault(d =>
                    string.Equals(d.Id, defaultDataTypeId, StringComparison.OrdinalIgnoreCase)
                );
                problems.Error(
                    settingsPath,
                    $"The defaultDataType '{defaultDataTypeId}' is not a data type in config/applicationmetadata.json."
                        + (sameIgnoringCase is null ? "" : $" Did you mean '{sameIgnoringCase.Id}'?")
                );
                return null;
            }
        }
        else
        {
            defaultDataType = dataTypes.FirstOrDefault(d => d.AppLogic?.ClassRef is not null);
            if (defaultDataType is null)
            {
                problems.Error(
                    settingsPath,
                    "No defaultDataType is set, and config/applicationmetadata.json has no data type with appLogic."
                );
                return null;
            }
        }

        var pages = ImmutableArray.CreateBuilder<PageComponent>(order.Count);
        foreach (var page in order)
        {
            if (folderFiles.GetLayout(page) is not { } pageBytes)
            {
                problems.Error(
                    settingsPath,
                    $"The page '{page}' is listed, but ui/{folderId}/layouts/{page}.json does not exist."
                );
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(pageBytes, AppFileJson.DocumentOptions);
                pages.Add(PageComponent.Parse(document.RootElement, page, folderId));
            }
            catch (JsonException e)
            {
                problems.Error($"ui/{folderId}/layouts/{page}.json", e.Message);
            }
        }

        if (pages.Count != order.Count)
        {
            return null;
        }

        return new UiFolderComponent(pages.MoveToImmutable(), folderId, defaultDataType.Id);
    }
}

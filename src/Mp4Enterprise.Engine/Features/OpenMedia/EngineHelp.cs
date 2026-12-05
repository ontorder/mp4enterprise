using Mp4Enterprise.Engine.Details;
using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// Every explanation the engine can show, gathered from the layers that own the wording (the box parsers, the details
/// pages, and later the box and codec analyzers). The catalog refuses two entries with one id, so a clash between layers
/// is found the first time anything asks for help.
/// </summary>
internal static class EngineHelp
{
    public static HelpCatalog Catalog { get; } = new(
        [.. MovieHelp.All, .. DetailsHelp.All, .. BoxHelp.All, .. AvcHelp.All, .. AacHelp.All]);
}

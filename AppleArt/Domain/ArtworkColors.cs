// Apple Music's artwork colors, six-digit hex without "#". A saved result without this object predates it.
public record ArtworkColors(
    string? BgColor = null,
    string? TextColor1 = null,
    string? TextColor2 = null,
    string? TextColor3 = null,
    string? TextColor4 = null
)
{
    public static readonly ArtworkColors None = new();
}

namespace ILumensLighting;

public class Si2LightingItem
{
    public string Id { get; set; } = string.Empty;
    public int Index { get; set; }
    public string Label { get; set; } = string.Empty;
}

public class Si2LightingZone : Si2LightingItem
{
    public int Level { get; set; }
}
namespace Recall.Core;

public interface IEncoder : ITokenCounter
{
    Profile Profile { get; }
    int Dimensions { get; }
    float MinimumSimilarity { get; }
    float[] Query(string text);
    float[][] Passages(Passage[] passages);
}

public interface IModels
{
    IEncoder Resolve(Profile profile);
}

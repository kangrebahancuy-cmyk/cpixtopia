using PixelWorldsServer.Protocol.Constants;
using PixelWorldsServer.Protocol.Worlds;

namespace PixelWorldsServer.Protocol.Utils;

public static class Seeds
{
    private static BlockType m_TempHolder;
    private static readonly Dictionary<BlockTuple, BlockType> m_CrossBreedings = new();

    public static void Clear()
    {
        m_CrossBreedings.Clear();
    }

    public static void SetFirstCrossBreedingPart(string firstPart, int _)
    {
        m_TempHolder = (BlockType)int.Parse(firstPart);
    }

    public static void AddCrossBreeding(string secondPart, int index)
    {
        var newSecond = (BlockType)int.Parse(secondPart);
        var blockTuple = new BlockTuple(m_TempHolder, newSecond);
        m_CrossBreedings[blockTuple] = (BlockType)index;
    }

    public static BlockType GetCrossBreedingResult(BlockTuple query)
    {
        if (m_CrossBreedings.ContainsKey(query))
        {
            return m_CrossBreedings[query];
        }
        return BlockType.None;
    }

    // blocks-config.csv only has complexity for ~200 blocks; cross-bred results usually have none
    // (0 => 8640000s = 100 days). Derive it from the recipe: complexity(result) = complexity(a) + complexity(b).
    private static int ResolveComplexity(BlockType blockType, int depth = 0)
    {
        int complexity = ConfigData.BlockComplexity[(int)blockType];
        if (complexity > 0 || depth >= 16)
        {
            return complexity;
        }

        var recipe = GetBlockTuple(blockType);
        if (recipe is null)
        {
            return 0;
        }

        int first = ResolveComplexity(recipe.First, depth + 1);
        int second = ResolveComplexity(recipe.Second, depth + 1);
        return first > 0 && second > 0 ? first + second : 0;
    }

    public static SeedData GenerateSeedData(BlockType typeOfSeed, Vector2i pos, bool isMixed = false)
    {
        int blockComplexity = ResolveComplexity(typeOfSeed);
        int growthDurationSeconds = SeedData.CalculateGrowthTimeInSeconds(blockComplexity);
        int growthTimeInSeconds = ConfigData.GrowthTimeInSeconds[(int)typeOfSeed];
        if (growthTimeInSeconds != ConfigData.DefaultGrowthTimeInSeconds)
        {
            growthDurationSeconds = growthTimeInSeconds;
        }

        return new SeedData(typeOfSeed, pos, growthDurationSeconds, isMixed);
    }

    public static BlockTuple? GetBlockTuple(BlockType blockType)
    {
        foreach (var (key, value) in m_CrossBreedings)
        {
            if (value == blockType)
            {
                return key;
            }
        }

        return null;
    }
}


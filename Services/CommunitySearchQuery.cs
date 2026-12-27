using System.Text;
using System.Text.RegularExpressions;

namespace MicLauncher.Services;

/// <summary>社区搜索开关（来自设置 → 下载）。</summary>
public sealed record CommunitySearchOptions(bool FuzzySearch = false, bool ChineseToEnglish = false);

/// <summary>一次社区搜索的查询改写结果。</summary>
public sealed class CommunitySearchPlan
{
    public string RawQuery { get; init; } = "";
    /// <summary>实际用于搜索的主查询（翻译 + 模糊纠正后的结果）。</summary>
    public string EffectiveQuery { get; init; } = "";
    /// <summary>按优先级排列的候选查询；主查询没有结果时依次回退（原词 / 分词）。</summary>
    public IReadOnlyList<string> Candidates { get; init; } = Array.Empty<string>();
    public bool Translated { get; init; }
    public bool FuzzyCorrected { get; init; }
    /// <summary>是否使用了在线机器翻译兜底。</summary>
    public bool MachineTranslated { get; init; }
    public string Note { get; init; } = "";
}

/// <summary>
/// 社区搜索（Modrinth / CurseForge）的查询改写：
///  - 中文搜英文：内置 Minecraft 常见中文术语词典，最长匹配后转成英文关键词（如「小地图」→ minimap、「优化」→ optimization）；
///  - 模糊匹配：英文常见词拼写纠错（编辑距离）和前缀补全（如 optimizaton → optimization、minim → minimap），
///    多词查询还会在主查询无结果时回退到单词查询。
/// 两个功能都可以在 设置 → 下载 中关闭；关闭时按原始输入搜索。
/// </summary>
public static class CommunitySearchQuery
{
    private const int MaxPhraseLength = 8;

    private static readonly Dictionary<string, string> ChineseTerms = new(StringComparer.Ordinal)
    {
        ["小地图"] = "minimap", ["大地图"] = "world map", ["地图"] = "map",
        ["优化"] = "optimization", ["性能"] = "performance",
        ["光影包"] = "shaders", ["光影"] = "shaders",
        ["材质包"] = "resource pack", ["材质"] = "texture pack", ["资源包"] = "resource pack",
        ["整合包"] = "modpack", ["模组包"] = "modpack", ["模组"] = "mod",
        ["机械动力"] = "create", ["暮色森林"] = "twilight forest", ["植物魔法"] = "botania",
        ["拔刀剑"] = "slashblade", ["等价交换"] = "projecte", ["工业时代"] = "industrial", ["工业"] = "industrial",
        ["科技"] = "tech", ["魔法"] = "magic", ["冒险"] = "adventure", ["生存"] = "survival",
        ["建筑"] = "building", ["食物"] = "food", ["背包"] = "inventory", ["物品栏"] = "inventory",
        ["存储"] = "storage", ["任务"] = "quest", ["地牢"] = "dungeon", ["怪物"] = "mob", ["生物"] = "mob",
        ["枪械"] = "gun", ["枪"] = "gun", ["女仆"] = "maid", ["农夫"] = "farmer",
        ["汉化"] = "translation", ["翻译"] = "translation", ["附魔"] = "enchantment", ["药水"] = "potion",
        ["家具"] = "furniture", ["装饰"] = "decoration", ["自动化"] = "automation", ["能源"] = "energy",
        ["电力"] = "power", ["铁路"] = "railway", ["火车"] = "train", ["交通"] = "transport",
        ["飞机"] = "aircraft", ["航空"] = "aviation", ["村庄"] = "village", ["结构"] = "structure",
        ["地形"] = "terrain", ["世界生成"] = "world generation", ["生成"] = "generation",
        ["配方"] = "recipe", ["合成表"] = "recipe", ["指南"] = "guide", ["教程"] = "tutorial",
        ["界面"] = "ui", ["动画"] = "animation", ["声音"] = "sound", ["音效"] = "sound",
        ["光照"] = "lighting", ["动态光源"] = "dynamic lights", ["光源"] = "light",
        ["渲染"] = "rendering", ["帧率"] = "fps", ["工具"] = "tools", ["实用"] = "utility",
        ["武器"] = "weapon", ["装备"] = "gear", ["护甲"] = "armor", ["战斗"] = "combat",
        ["生物群系"] = "biome", ["维度"] = "dimension", ["传送门"] = "portal", ["传送"] = "teleport",
        ["天气"] = "weather", ["季节"] = "seasons", ["睡觉"] = "sleep",
        ["连锁采集"] = "veinminer", ["一键砍树"] = "treecapitator", ["自动整理"] = "sorting", ["整理"] = "sorting",
        ["合成"] = "crafting", ["村民"] = "villager", ["交易"] = "trade", ["经济"] = "economy",
        ["商店"] = "shop", ["领地"] = "claim", ["保护"] = "protection", ["箱子"] = "chest",
        ["物品"] = "item", ["方块"] = "block", ["洞穴"] = "cave", ["矿石"] = "ore",
        ["挖矿"] = "mining", ["农业"] = "farming", ["农场"] = "farm", ["动物"] = "animals",
        ["宠物"] = "pets", ["龙"] = "dragon", ["宝可梦"] = "cobblemon", ["坦克"] = "tank",
        ["载具"] = "vehicles", ["汽车"] = "cars", ["飞行"] = "flying", ["钓鱼"] = "fishing",
        ["烹饪"] = "cooking", ["饮料"] = "drinks", ["咖啡"] = "coffee", ["茶"] = "tea",
        ["蛋糕"] = "cake", ["酒"] = "alcohol", ["剑"] = "sword", ["弓"] = "bow",
        ["法术"] = "spell", ["技能"] = "skill", ["天赋"] = "talent", ["等级"] = "level",
        ["经验"] = "experience", ["职业"] = "job", ["对话"] = "dialogue", ["首领"] = "boss",
        ["骑乘"] = "riding", ["船只"] = "boats", ["潜艇"] = "submarine", ["火箭"] = "rocket",
        ["太空"] = "space", ["星球"] = "planet", ["银河"] = "galaxy", ["宇宙"] = "universe",
        ["星际"] = "interstellar", ["未来"] = "future", ["蒸汽"] = "steam", ["机械"] = "machine",
        ["齿轮"] = "gear", ["物流"] = "logistics", ["管道"] = "pipes", ["传送带"] = "conveyor",
        ["能量"] = "energy", ["核"] = "nuclear", ["反应堆"] = "reactor", ["发电机"] = "generator",
        ["电池"] = "battery", ["太阳能"] = "solar", ["风能"] = "wind", ["水力"] = "water",
        ["炼金"] = "alchemy", ["符文"] = "rune", ["仪式"] = "ritual", ["祭坛"] = "altar",
        ["灵魂"] = "soul", ["血液"] = "blood", ["吸血鬼"] = "vampire", ["狼人"] = "werewolf",
        ["僵尸"] = "zombie", ["骷髅"] = "skeleton", ["末影"] = "ender", ["下界"] = "nether",
        ["地狱"] = "nether", ["末地"] = "end", ["天堂"] = "heaven", ["空岛"] = "skyblock",
        ["角色扮演"] = "rpg", ["恐怖"] = "horror", ["解谜"] = "puzzle", ["剧情"] = "story",
        ["跑酷"] = "parkour", ["小游戏"] = "minigame", ["服务器"] = "server", ["多人"] = "multiplayer",
        ["联机"] = "multiplayer", ["单人"] = "singleplayer", ["字体"] = "font", ["鼠标"] = "mouse",
        ["键位"] = "keybind", ["配置"] = "config", ["设置"] = "settings", ["调试"] = "debug",
        ["提示"] = "tooltip", ["通知"] = "notification", ["成就"] = "advancement", ["进度"] = "advancement",
        ["音乐"] = "music", ["录屏"] = "recording", ["截图"] = "screenshot", ["相机"] = "camera",
        ["缩放"] = "zoom", ["颜色"] = "color", ["外观"] = "cosmetic", ["披风"] = "cape",
        ["皮肤"] = "skin", ["猫"] = "cat", ["狗"] = "dog", ["精灵"] = "pokemon",
        ["高亮"] = "highlight", ["搜索"] = "search", ["写实"] = "realistic", ["真实感"] = "realistic",
        ["高清"] = "high resolution", ["卡通"] = "cartoon", ["像素"] = "pixel", ["简约"] = "simple",
        ["现代"] = "modern", ["可爱"] = "cute", ["二次元"] = "anime", ["动漫"] = "anime",
        ["科幻"] = "sci-fi", ["中世纪"] = "medieval", ["樱花"] = "cherry blossom", ["天空"] = "sky",
        ["云"] = "clouds", ["星星"] = "stars", ["月亮"] = "moon", ["太阳"] = "sun",
        ["城堡"] = "castle", ["房屋"] = "house", ["城镇"] = "town", ["城市"] = "city",
        ["桥"] = "bridge", ["种子"] = "seed", ["作物"] = "crops", ["附魔台"] = "enchanting",
        ["方块实体"] = "block entity", ["区块"] = "chunk", ["电梯"] = "elevator", ["楼梯"] = "stairs",
        ["我的世界"] = "minecraft", ["高清修复"] = "optifine", ["附魔书"] = "enchanted book",
        ["村民交易"] = "villager trade", ["多人游戏"] = "multiplayer", ["单人游戏"] = "singleplayer",
        ["材质光影"] = "shaders", ["家具装饰"] = "furniture decoration", ["实用工具"] = "utility tools",
        // 常用中文模组名 / 玩家俗称（如「苹果皮」= AppleSkin）
        ["苹果皮"] = "appleskin", ["模组菜单"] = "mod menu",
        ["钠"] = "sodium", ["锂"] = "lithium", ["磷"] = "phosphor", ["铟"] = "indium", ["铁氧体"] = "ferritecore",
        ["星光"] = "starlight",
        ["更好的战斗"] = "better combat", ["史诗战斗"] = "epic fight",
        ["农夫乐事"] = "farmers delight", ["车万女仆"] = "touhou little maid", ["车万"] = "touhou",
        ["神秘时代"] = "thaumcraft", ["通用机械"] = "mekanism", ["热力膨胀"] = "thermal expansion",
        ["沉浸工程"] = "immersive engineering", ["匠魂"] = "tinkers construct", ["林业"] = "forestry",
        ["应用能源2"] = "applied energistics 2", ["应用能源"] = "applied energistics",
        ["无中生有"] = "ex nihilo", ["更多实用设备"] = "extra utilities", ["夸克"] = "quark",
        ["自动钓鱼"] = "autofish", ["伤害显示"] = "damage indicators", ["连锁挖矿"] = "veinminer"
    };

    // 英文模糊匹配词表：Minecraft 常见搜索关键词 + 常用模组/加载器名。
    private const string ExtraVocabulary =
        "minecraft mod mods modpack modpacks resourcepack resourcepacks datapack datapacks " +
        "fabric forge neoforge quilt iris optifine sodium lithium indium phosphor ferritecore " +
        "jei rei emi xaero journeymap jade wthit appleskin patchouli geckolib architectury cloth " +
        "api library libraries client server servers multiplayer singleplayer " +
        "optimization optimizations performance shader shaders shaderpack shaderpacks minimap minimaps " +
        "furniture storage inventory backpack backpacks quest quests dungeon dungeons mob mobs gun guns " +
        "maid maids farmer farmers translation translations enchantment enchantments potion potions " +
        "decoration decorations automation energy power railway railways train trains transport " +
        "aircraft aviation village villages structure structures generation recipe recipes guide guides " +
        "tutorial tutorials animation animations sound sounds lighting rendering fps tools utility utilities " +
        "weapon weapons gear armor armour combat biome biomes dimension dimensions teleport weather seasons " +
        "sleep veinminer treecapitator sorting crafting villager villagers trade economy shop claim claims " +
        "protection chest chests block blocks cave caves ore ores mining farming farm farms animals pets " +
        "dragon dragons cobblemon tank tanks vehicles cars flying fishing cooking drinks coffee tea cake " +
        "alcohol sword swords bow bows spell spells skill skills talent talents level levels experience job jobs " +
        "dialogue boss bosses riding boats submarine rocket space planet planets galaxy universe interstellar " +
        "future steam machine machines gear gears logistics pipes conveyor nuclear reactor generator battery " +
        "solar wind water alchemy rune runes ritual altar soul blood vampire werewolf zombie zombies skeleton " +
        "ender nether end heaven portal portals skyblock rpg horror puzzle story parkour minigame minigames " +
        "font fonts mouse keybind keybinds config settings debug tooltip tooltips notification notifications " +
        "advancement advancements music recording screenshot screenshots camera zoom color colors cosmetic " +
        "cosmetics cape capes skin skins cat cats dog dogs pokemon highlight highlights search light lights " +
        "realistic cartoon pixel simple modern cute anime medieval cherry blossom sky clouds stars moon sun " +
        "castle house houses town city bridge seed seeds crops chunk chunks elevator stairs rotation " +
        "mekanism thermal immersive engineering tinkers construct forestry nihilo thaumcraft applied energistics " +
        "extra utilities farmers delight farmersdelight create createadditions copycats steam rails " +
        "travelers backpacks sophisticated refined ae2 botania blood magic ars nouveau occultism astral " +
        "sorcery electroblob wizardry mowzies alex cataclysm twilight forest blue skies divine prominence " +
        "better dungeon arise simply swords epic fight apotheosis enigmatic legacy projecte equivalent exchange " +
        "slashblade pixelmon generators dynamics expansion mystical agriculture agradditions pam harvestcraft " +
        "cooking blockheads create mekanism sodium iris ferritecore architectury multithreading entity " +
        "culling particles dynamic lights smooth fps boost fixes bugfix bugfixes";

    private static readonly HashSet<string> Vocabulary = BuildVocabulary();
    private static readonly Regex CjkRegex = new(@"[\u3400-\u4DBF\u4E00-\u9FFF]", RegexOptions.Compiled);
    private static readonly Regex TokenRegex = new(@"^([^\p{L}\p{N}]*)([\p{L}\p{N}'\-\u2019]*)([^\p{L}\p{N}]*)$", RegexOptions.Compiled);

    private static HashSet<string> BuildVocabulary()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in ExtraVocabulary.Split(' ', StringSplitOptions.RemoveEmptyEntries)) set.Add(word);
        foreach (var en in ChineseTerms.Values)
            foreach (var word in en.Split(' ', StringSplitOptions.RemoveEmptyEntries)) set.Add(word);
        return set;
    }

    private static bool ContainsCjk(string text) => CjkRegex.IsMatch(text);

    private static string Normalize(string? text)
        => Regex.Replace((text ?? "").Trim(), @"\s+", " ");

    private static string ReplacePunctuation(string text)
        => Regex.Replace(text, @"[\p{P}\p{S}]+", " ");

    /// <summary>把中文关键词替换成英文；没有命中任何中文词时原样返回。</summary>
    public static string TranslateToEnglish(string input, out bool translated)
    {
        translated = false;
        if (!ContainsCjk(input)) return input;
        var sb = new StringBuilder();
        var hits = 0;
        for (var i = 0; i < input.Length;)
        {
            var c = input[i];
            if (c >= '\u3400' && c <= '\u9FFF')
            {
                var matched = false;
                var max = Math.Min(MaxPhraseLength, input.Length - i);
                for (var len = max; len >= 1; len--)
                {
                    var sub = input.Substring(i, len);
                    if (!ChineseTerms.TryGetValue(sub, out var en)) continue;
                    sb.Append(' ').Append(en).Append(' ');
                    i += len;
                    hits++;
                    matched = true;
                    break;
                }
                if (!matched) i++;
                continue;
            }
            if (char.IsLetterOrDigit(c) || c == '\'' || c == '-' || c == '.' || c == '+') sb.Append(c);
            else if (char.IsWhiteSpace(c) || c > '\u007F') sb.Append(' ');
            else sb.Append(' ');
            i++;
        }
        if (hits == 0) return input;
        var result = Normalize(sb.ToString());
        if (result.Length == 0) return input;
        translated = !string.Equals(result, input, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static string CorrectToken(string token, out bool changed)
    {
        changed = false;
        if (token.Length < 4) return token;
        if (!token.All(c => char.IsLetter(c) || c == '\'' || c == '-')) return token;
        var lower = token.ToLowerInvariant();
        if (Vocabulary.Contains(lower)) return token;

        // 前缀补全：optimiz → optimization、minim → minimap（至少 5 个字符，取最短候选避免过宽）。
        if (lower.Length >= 5)
        {
            string? prefixBest = null;
            foreach (var word in Vocabulary)
            {
                if (word.Length <= lower.Length || !word.StartsWith(lower, StringComparison.Ordinal)) continue;
                if (prefixBest is null || word.Length < prefixBest.Length) prefixBest = word;
            }
            if (prefixBest is not null)
            {
                changed = true;
                return prefixBest;
            }
        }

        // 拼写纠错：短词允许 1 个编辑距离，长词（≥9）允许 2 个。
        var allowance = lower.Length >= 9 ? 2 : 1;
        string? best = null;
        var bestDist = int.MaxValue;
        foreach (var word in Vocabulary)
        {
            if (Math.Abs(word.Length - lower.Length) > allowance) continue;
            var d = EditDistance(lower, word, allowance);
            if (d >= bestDist) continue;
            bestDist = d;
            best = word;
            if (d == 0) break;
        }
        if (best is not null && bestDist <= allowance)
        {
            changed = true;
            return best;
        }
        return token;
    }

    private static int EditDistance(string a, string b, int cutoff)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            var rowMin = cur[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
                if (cur[j] < rowMin) rowMin = cur[j];
            }
            if (rowMin > cutoff) return cutoff + 1;
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>对英文查询做逐词拼写纠正 / 前缀补全；有改动时 changed=true。</summary>
    public static string FuzzyCorrect(string query, out bool changed)
    {
        changed = false;
        if (string.IsNullOrWhiteSpace(query)) return query;
        var parts = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var m = TokenRegex.Match(part);
            if (!m.Success)
            {
                result.Add(part);
                continue;
            }
            var core = m.Groups[2].Value;
            if (core.Length == 0)
            {
                result.Add(part);
                continue;
            }
            var corrected = CorrectToken(core, out var tokenChanged);
            if (tokenChanged) changed = true;
            result.Add(m.Groups[1].Value + corrected + m.Groups[3].Value);
        }
        return string.Join(' ', result);
    }

    /// <summary>
    /// 带在线机翻兜底的查询改写：词典命中的中文词直接采用；词典未覆盖的连续中文片段交给
    /// <paramref name="machineTranslate"/>（MyMemory）；机翻失败时自动退回词典 / 原文。
    /// </summary>
    public static async Task<CommunitySearchPlan> BuildAsync(string? query, bool fuzzySearch, bool chineseToEnglish,
        Func<string, CancellationToken, Task<string?>>? machineTranslate = null, CancellationToken ct = default)
    {
        var raw = Normalize(query);
        if (raw.Length == 0 || !chineseToEnglish || !ContainsCjk(raw) || machineTranslate is null)
            return Build(raw, fuzzySearch, chineseToEnglish);

        var dictTranslated = TranslateToEnglish(raw, out var dictUsed);
        var dictQuery = dictUsed && dictTranslated.Length > 0 ? dictTranslated : raw;

        var totalCjk = CountCjk(raw);
        var coveredCjk = dictUsed ? CountCoveredCjk(raw) : 0;
        // 词典全部覆盖（如「苹果皮」「机械动力」）：直接沿用现有词典结果，不联网机翻。
        if (totalCjk == 0 || coveredCjk >= totalCjk)
            return Build(raw, fuzzySearch, chineseToEnglish);

        string machineQuery = "";
        try
        {
            machineQuery = Normalize(await machineTranslate(raw, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("在线机翻查询失败，回退到内置词典/原文", ex);
        }
        if (machineQuery.Length == 0)
            return Build(raw, fuzzySearch, chineseToEnglish);

        // 词典覆盖率 ≥ 60% 时查询以专有名词/模组名为主：词典结果做主查询，整句机翻做备用；
        // 覆盖率较低时是普通中文描述（如「更好看的天空」「自动切换工具」）：整句机翻做主查询。
        var dictFirst = dictUsed && coveredCjk * 10 >= totalCjk * 6;
        var candidates = new List<string>();
        void Add(string? candidate)
        {
            var q = Normalize(candidate);
            if (q.Length == 0) return;
            if (candidates.Any(x => x.Equals(q, StringComparison.OrdinalIgnoreCase))) return;
            candidates.Add(q);
        }
        if (dictFirst)
        {
            Add(dictQuery);
            Add(machineQuery);
        }
        else
        {
            Add(machineQuery);
            if (dictUsed) Add(dictQuery);
        }
        Add(raw);

        // 机翻得到的是普通英文词句，不能再拿只覆盖 MC 术语的拼写纠正词表去“纠错”
        // （否则会把 looking 变成 cooking、travel 变成 travelers）。因此机翻路径不做 FuzzyCorrect。
        var note = dictFirst
            ? $"中文 → 英文（词典优先，机翻备用）：{candidates[0]}"
            : $"中文 → 英文（机翻）：{candidates[0]}";
        return new CommunitySearchPlan
        {
            RawQuery = raw,
            EffectiveQuery = candidates[0],
            Candidates = candidates,
            Translated = true,
            FuzzyCorrected = false,
            MachineTranslated = true,
            Note = note
        };
    }

    private static int CountCjk(string text)
    {
        var n = 0;
        foreach (var c in text)
            if (c >= '\u3400' && c <= '\u9FFF') n++;
        return n;
    }

    /// <summary>统计最长匹配词典覆盖了多少个汉字（用于判断查询是「专名」为主还是「普通描述」为主）。</summary>
    private static int CountCoveredCjk(string text)
    {
        var covered = 0;
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c < '\u3400' || c > '\u9FFF')
            {
                i++;
                continue;
            }
            var matched = false;
            var max = Math.Min(MaxPhraseLength, text.Length - i);
            for (var len = max; len >= 1; len--)
            {
                if (!ChineseTerms.ContainsKey(text.Substring(i, len))) continue;
                covered += len;
                i += len;
                matched = true;
                break;
            }
            if (!matched) i++;
        }
        return covered;
    }

    public static CommunitySearchPlan Build(string? query, bool fuzzySearch, bool chineseToEnglish)
    {
        var raw = Normalize(query);
        if (raw.Length == 0)
        {
            return new CommunitySearchPlan
            {
                RawQuery = "", EffectiveQuery = "", Candidates = new[] { "" }
            };
        }

        var candidates = new List<string>();
        void Add(string? candidate)
        {
            var q = Normalize(candidate);
            if (q.Length == 0) return;
            if (candidates.Any(x => x.Equals(q, StringComparison.OrdinalIgnoreCase))) return;
            candidates.Add(q);
        }

        var translated = raw;
        var didTranslate = false;
        if (chineseToEnglish && ContainsCjk(raw))
        {
            var t = TranslateToEnglish(raw, out var changed);
            if (changed && t.Length > 0)
            {
                translated = t;
                didTranslate = true;
            }
        }

        var effective = translated;
        var didFuzzy = false;
        if (fuzzySearch)
            effective = FuzzyCorrect(translated, out didFuzzy);

        Add(effective);
        if (didTranslate) Add(translated);
        Add(raw);

        // 多词查询：主查询、原词都无结果时回退到单词搜索（最长词优先，最多 2 个）。
        var tokens = Regex.Matches(effective, @"[A-Za-z][A-Za-z0-9'\-\u2019]{2,}")
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.Length).Take(2).ToList();
        if (fuzzySearch && tokens.Count > 1)
            foreach (var token in tokens) Add(token);

        var note = (didTranslate ? $"中文 → 英文：{effective}" : "") +
                   (didTranslate && didFuzzy ? "；" : "") +
                   (didFuzzy ? $"模糊匹配：{effective}" : "");
        return new CommunitySearchPlan
        {
            RawQuery = raw,
            EffectiveQuery = candidates[0],
            Candidates = candidates,
            Translated = didTranslate,
            FuzzyCorrected = didFuzzy,
            Note = note
        };
    }
}

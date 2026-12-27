using System.Globalization;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>歌单 / 推荐 / 每日推荐 / 我喜欢的音乐 / 收藏与歌单编辑 / 歌单与专辑搜索。</summary>
public sealed partial class NetEaseMusicClient
{
    private const int SongDetailBatchSize = 500;

    /* ------------------------------------------------------------ 搜索（细化） */

    /// <summary>
    /// 搜索歌单（/api/cloudsearch/pc，type=1000），读取 result.playlists 并归一化为 <see cref="NetEasePlaylist"/>。
    /// 返回空列表表示没有匹配结果；接口错误抛 NetEaseApiException。
    /// </summary>
    public async Task<IReadOnlyList<NetEasePlaylist>> SearchPlaylistsAsync(
        string keyword,
        int limit = 30,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSearchArguments(keyword, limit);

        var body = new Dictionary<string, object?>
        {
            ["s"] = keyword.Trim(),
            ["type"] = 1000,
            ["limit"] = limit,
            ["offset"] = 0,
        };
        var root = await _transport.PostAsync("/api/cloudsearch/pc", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "搜索歌单");
        var result = NetEaseJson.GetObject(root, "result");
        var playlists = result is { } r ? NetEaseJson.GetArray(r, "playlists") : null;
        return NormalizePlaylists(playlists);
    }

    /// <summary>
    /// 搜索专辑并按专辑顺序展开其中的歌曲（/api/cloudsearch/pc，type=10，读取 result.albums[].songs）。
    /// 与插件搜索的 album 分支一致；返回的歌曲同样兼容 ar/artists、al/album、dt/duration。
    /// 注意：2026-12 实测云端搜索返回的 albums[].songs 均为空数组，此时会逐张调用 /api/v1/album/{id} 补齐
    /// （每张专辑一次额外请求，所以 limit 越大耗时越长；若服务端已内嵌 songs 则不会额外请求）。
    /// limit 表示参与展开的专辑数量上限（与云搜索 type=10 的 limit 一致），返回这些专辑的全部歌曲。
    /// </summary>
    public async Task<IReadOnlyList<NetEaseTrack>> SearchAlbumSongsAsync(
        string keyword,
        int limit = 30,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSearchArguments(keyword, limit);

        var body = new Dictionary<string, object?>
        {
            ["s"] = keyword.Trim(),
            ["type"] = 10,
            ["limit"] = limit,
            ["offset"] = 0,
        };
        var root = await _transport.PostAsync("/api/cloudsearch/pc", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "搜索专辑");

        var result = NetEaseJson.GetObject(root, "result");
        var albums = result is { } r ? NetEaseJson.GetArray(r, "albums") : null;
        if (albums is not { } albumArray) return Array.Empty<NetEaseTrack>();

        var tracks = new List<NetEaseTrack>();
        foreach (var album in albumArray.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var songs = NetEaseJson.GetArray(album, "songs");
            var normalized = NormalizeTracks(songs);
            if (normalized.Count == 0)
            {
                var albumId = NetEaseJson.GetLong(album, "id");
                if (albumId <= 0) continue;
                normalized = await FetchAlbumSongsAsync(albumId, ct).ConfigureAwait(false);
            }
            foreach (var track in normalized) tracks.Add(track);
        }
        return tracks;
    }

    /* ------------------------------------------------------------ 歌单 / 推荐 */

    /// <summary>
    /// 获取指定用户的歌单（/api/user/playlist，uid + limit=1000 + offset=0）。
    /// 未登录时直接返回空列表，不发请求（与插件“只在已登录时加载我的歌单”一致；服务端对未登录请求实际会返回
    /// 该用户的公开歌单，并不会返回 301）；已登录时 code=301 或没有歌单也返回空列表，不抛异常。
    /// 风控/网络等真实故障仍抛 NetEaseApiException。
    /// </summary>
    public async Task<IReadOnlyList<NetEasePlaylist>> GetUserPlaylistsAsync(long userId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId), userId, "用户 ID 必须为正整数。");
        if (!IsLoggedIn) return Array.Empty<NetEasePlaylist>();

        var body = new Dictionary<string, object?>
        {
            ["uid"] = userId,
            ["limit"] = 1000,
            ["offset"] = 0,
        };
        var root = await _transport.PostAsync("/api/user/playlist", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 301) return Array.Empty<NetEasePlaylist>();
        EnsureSuccess(root, "获取歌单列表");
        return NormalizePlaylists(NetEaseJson.GetArray(root, "playlist"));
    }

    /// <summary>
    /// 获取歌单详情（/api/v6/playlist/detail，id + n=1000 + s=8）。
    /// 当返回的 tracks 少于 trackIds 时，按 trackIds 以 /api/v3/song/detail 每批 500 首补齐，并按 trackIds 的顺序排列。
    /// 歌单不存在或不可见时抛 NetEaseApiException（中文消息）。
    /// </summary>
    public async Task<NetEasePlaylistDetail> GetPlaylistDetailAsync(long playlistId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (playlistId <= 0) throw new ArgumentOutOfRangeException(nameof(playlistId), playlistId, "歌单 ID 必须为正整数。");

        var body = new Dictionary<string, object?>
        {
            ["id"] = playlistId,
            ["n"] = 1000,
            ["s"] = 8,
        };
        var root = await _transport.PostAsync("/api/v6/playlist/detail", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "获取歌单详情");

        var raw = NetEaseJson.GetObject(root, "playlist");
        if (raw is not { } playlistElement) throw new NetEaseApiException("歌单不存在或不可见。");
        var playlist = NormalizePlaylist(playlistElement);
        if (playlist is null) throw new NetEaseApiException("歌单不存在或不可见。");

        var tracks = NormalizeTracks(NetEaseJson.GetArray(playlistElement, "tracks")).ToList();

        var trackIds = new List<long>();
        if (NetEaseJson.GetArray(playlistElement, "trackIds") is { } idArray)
        {
            foreach (var entry in idArray.EnumerateArray())
            {
                var id = entry.ValueKind switch
                {
                    JsonValueKind.Object => NetEaseJson.GetLong(entry, "id"),
                    JsonValueKind.Number => entry.TryGetInt64(out var numeric) ? numeric : 0,
                    JsonValueKind.String => long.TryParse(entry.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
                    _ => 0,
                };
                if (id > 0) trackIds.Add(id);
            }
        }

        if (trackIds.Count > tracks.Count)
        {
            var loaded = new Dictionary<long, NetEaseTrack>();
            foreach (var track in tracks) loaded[track.Id] = track;

            for (var offset = 0; offset < trackIds.Count; offset += SongDetailBatchSize)
            {
                var count = Math.Min(SongDetailBatchSize, trackIds.Count - offset);
                var chunk = trackIds.GetRange(offset, count);
                var songs = await FetchSongDetailsAsync(chunk, ct).ConfigureAwait(false);
                foreach (var song in songs) loaded[song.Id] = song;
            }

            var ordered = new List<NetEaseTrack>(loaded.Count);
            foreach (var id in trackIds)
            {
                if (loaded.TryGetValue(id, out var track)) ordered.Add(track);
            }
            if (ordered.Count > 0) tracks = ordered;
            else tracks = loaded.Values.ToList();
        }

        return new NetEasePlaylistDetail
        {
            Playlist = playlist,
            Tracks = tracks,
            Description = NetEaseJson.GetString(playlistElement, "description") ?? "",
        };
    }

    /// <summary>
    /// 获取个性化推荐歌单（/api/personalized/playlist，limit + total=true + n=1000），无需登录。
    /// </summary>
    public async Task<IReadOnlyList<NetEasePlaylist>> GetRecommendedPlaylistsAsync(int limit = 12, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (limit < 1 || limit > 100) throw new ArgumentOutOfRangeException(nameof(limit), limit, "推荐数量必须在 1 到 100 之间。");

        var body = new Dictionary<string, object?>
        {
            ["limit"] = limit,
            ["total"] = true,
            ["n"] = 1000,
        };
        var root = await _transport.PostAsync("/api/personalized/playlist", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "获取推荐歌单");
        return NormalizePlaylists(NetEaseJson.GetArray(root, "result"));
    }

    /// <summary>
    /// 获取每日推荐歌曲（/api/v3/discovery/recommend/songs）。未登录时直接返回空列表，不发请求
    /// （与插件首页一致；实测服务端对未登录请求会返回 31 首访客推荐而不是 301，所以在客户端判断登录态）。
    /// 已登录但 code=301 或没有数据时也返回空列表，不抛异常；风控/网络等真实故障仍抛 NetEaseApiException。
    /// </summary>
    public async Task<IReadOnlyList<NetEaseTrack>> GetDailySongsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!IsLoggedIn) return Array.Empty<NetEaseTrack>();
        var root = await _transport.PostAsync("/api/v3/discovery/recommend/songs", null, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 301) return Array.Empty<NetEaseTrack>();
        EnsureSuccess(root, "获取每日推荐");

        var data = NetEaseJson.GetObject(root, "data");
        var songs = data is { } d ? NetEaseJson.GetArray(d, "dailySongs") : null;
        return NormalizeTracks(songs);
    }

    /// <summary>
    /// 查找“我喜欢的音乐”歌单 ID（优先 specialType==5，其次名称包含“喜欢的音乐”或 id==-1）。
    /// 未登录或找不到时返回 null，不抛异常。
    /// </summary>
    public async Task<long?> GetLikedPlaylistIdAsync(long userId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var playlists = await GetUserPlaylistsAsync(userId, ct).ConfigureAwait(false);
        return FindLikedPlaylist(playlists)?.Id;
    }

    /// <summary>
    /// 获取“我喜欢的音乐”中的全部歌曲（先按 <see cref="GetLikedPlaylistIdAsync"/> 找到歌单，再取歌单详情）。
    /// 未登录或找不到该歌单时返回空列表，不抛异常；其余接口错误照常抛出。
    /// </summary>
    public async Task<IReadOnlyList<NetEaseTrack>> GetLikedSongsAsync(long userId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var likedId = await GetLikedPlaylistIdAsync(userId, ct).ConfigureAwait(false);
        if (likedId is not { } id) return Array.Empty<NetEaseTrack>();
        var detail = await GetPlaylistDetailAsync(id, ct).ConfigureAwait(false);
        return detail.Tracks;
    }

    /// <summary>获取“我喜欢的音乐”中全部歌曲的 ID；未登录或找不到歌单时返回空列表。</summary>
    public async Task<IReadOnlyList<long>> GetLikedIdsAsync(long userId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var songs = await GetLikedSongsAsync(userId, ct).ConfigureAwait(false);
        return songs.Select(track => track.Id).ToList();
    }

    /// <summary>
    /// 与 <see cref="GetLikedSongsAsync"/> 相同，但用 null 区分“没有‘我喜欢的音乐’歌单/未登录”，
    /// 空列表表示歌单存在但没有歌曲。适合需要区分这两种状态的界面。
    /// </summary>
    public async Task<IReadOnlyList<NetEaseTrack>?> TryGetLikedSongsAsync(long userId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var likedId = await GetLikedPlaylistIdAsync(userId, ct).ConfigureAwait(false);
        if (likedId is not { } id) return null;
        var detail = await GetPlaylistDetailAsync(id, ct).ConfigureAwait(false);
        return detail.Tracks;
    }

    /* --------------------------------------------------- 收藏 / 歌单编辑操作 */

    /// <summary>
    /// 收藏 / 取消收藏歌曲（/api/radio/like，alg=itembased、trackId、like、time=3）。
    /// 未登录（code=301）抛“请先登录后再收藏/取消收藏”的 NetEaseApiException（Code=301）；其他接口错误同样抛出。
    /// </summary>
    public async Task LikeSongAsync(long trackId, bool like, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (trackId <= 0) throw new ArgumentOutOfRangeException(nameof(trackId), trackId, "歌曲 ID 必须为正整数。");

        var body = new Dictionary<string, object?>
        {
            ["alg"] = "itembased",
            ["trackId"] = trackId,
            ["like"] = like,
            ["time"] = 3,
        };
        var root = await _transport.PostAsync("/api/radio/like", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 301)
            throw new NetEaseApiException(like ? "请先登录后再收藏歌曲。" : "请先登录后再取消收藏。", 301);
        EnsureSuccess(root, like ? "收藏歌曲" : "取消收藏歌曲");
    }

    /// <summary>
    /// 把歌曲加入歌单（/api/playlist/manipulate/tracks，op=add + pid + trackIds JSON 字符串 + imme="true"）。
    /// 未登录抛 Code=301 的可读异常；code=502 表示歌单里可能已有该歌曲，异常 Code 保留为 502，便于界面切换为“移除”。
    /// </summary>
    public async Task AddToPlaylistAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var ids = ValidateTrackIds(playlistId, trackIds);
        var body = new Dictionary<string, object?>
        {
            ["op"] = "add",
            ["pid"] = playlistId,
            ["trackIds"] = BuildIdListJson(ids),
            ["imme"] = "true",
        };
        var root = await _transport.PostAsync("/api/playlist/manipulate/tracks", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 301) throw new NetEaseApiException("请先登录后再添加歌曲到歌单。", 301);
        if (code == 502)
        {
            var serverMessage = NetEaseApiErrors.CleanServerMessage(NetEaseJson.GetString(root, "message", "msg"));
            throw new NetEaseApiException(
                "添加到歌单失败（code=502）：" + (serverMessage ?? "歌单里可能已经有这首歌。"), 502);
        }
        EnsureSuccess(root, "添加歌曲到歌单");
    }

    /// <summary>
    /// 把歌曲从歌单移除（/api/playlist/manipulate/tracks，op=del + pid + trackIds JSON 字符串）。
    /// 未登录抛 Code=301 的可读异常。
    /// </summary>
    public async Task RemoveFromPlaylistAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var ids = ValidateTrackIds(playlistId, trackIds);
        var body = new Dictionary<string, object?>
        {
            ["op"] = "del",
            ["pid"] = playlistId,
            ["trackIds"] = BuildIdListJson(ids),
        };
        var root = await _transport.PostAsync("/api/playlist/manipulate/tracks", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 301) throw new NetEaseApiException("请先登录后再从歌单移除歌曲。", 301);
        EnsureSuccess(root, "从歌单移除歌曲");
    }

    /// <summary>
    /// 新建歌单（/api/playlist/create，name + privacy="0" + type="playlist"），返回新歌单 ID。
    /// 名称去掉首尾空白后不能为空；未登录抛 Code=301 的可读异常。
    /// </summary>
    public async Task<long> CreatePlaylistAsync(string name, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("歌单名称不能为空。", nameof(name));

        var body = new Dictionary<string, object?>
        {
            ["name"] = name.Trim(),
            ["privacy"] = "0",
            ["type"] = "playlist",
        };
        var root = await _transport.PostAsync("/api/playlist/create", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 301) throw new NetEaseApiException("请先登录后再新建歌单。", 301);
        EnsureSuccess(root, "新建歌单");

        var id = NetEaseJson.GetLong(root, "id");
        if (id <= 0 && NetEaseJson.GetObject(root, "playlist") is { } playlist)
            id = NetEaseJson.GetLong(playlist, "id");
        if (id <= 0) throw new NetEaseApiException("新建歌单失败：接口未返回歌单 ID。");
        return id;
    }

    /* ------------------------------------------------------------ 内部辅助 */

    private static void ValidateSearchArguments(string keyword, int limit)
    {
        if (string.IsNullOrWhiteSpace(keyword)) throw new ArgumentException("搜索关键词不能为空。", nameof(keyword));
        if (limit < 1 || limit > 100) throw new ArgumentOutOfRangeException(nameof(limit), limit, "每页数量必须在 1 到 100 之间。");
    }

    private static IReadOnlyList<long> ValidateTrackIds(long playlistId, IReadOnlyList<long> trackIds)
    {
        if (playlistId <= 0) throw new ArgumentOutOfRangeException(nameof(playlistId), playlistId, "歌单 ID 必须为正整数。");
        if (trackIds is null) throw new ArgumentNullException(nameof(trackIds));
        if (trackIds.Count == 0) throw new ArgumentException("歌曲 ID 列表不能为空。", nameof(trackIds));
        var ids = new List<long>(trackIds.Count);
        foreach (var id in trackIds)
        {
            if (id <= 0) throw new ArgumentOutOfRangeException(nameof(trackIds), id, "歌曲 ID 必须为正整数。");
            ids.Add(id);
        }
        return ids;
    }

    private static string BuildIdListJson(IReadOnlyList<long> ids) =>
        "[" + string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]";

    private static NetEasePlaylist? FindLikedPlaylist(IReadOnlyList<NetEasePlaylist> playlists)
    {
        foreach (var playlist in playlists)
        {
            if (playlist.SpecialType == 5) return playlist;
        }
        foreach (var playlist in playlists)
        {
            if (playlist.Id == -1 || playlist.Name.Contains("喜欢的音乐", StringComparison.Ordinal)) return playlist;
        }
        return null;
    }

    /// <summary>按 trackIds 分批取歌曲详情（/api/v3/song/detail，c=[{"id":...}]），用于补齐歌单里缺失的 tracks。</summary>
    private async Task<IReadOnlyList<NetEaseTrack>> FetchSongDetailsAsync(IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return Array.Empty<NetEaseTrack>();
        var songsParam = JsonSerializer.Serialize(ids.Select(id => new Dictionary<string, long> { ["id"] = id }));
        var body = new Dictionary<string, object?> { ["c"] = songsParam };
        var root = await _transport.PostAsync("/api/v3/song/detail", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "获取歌曲详情");
        return NormalizeTracks(NetEaseJson.GetArray(root, "songs"));
    }

    /// <summary>
    /// 专辑详情补齐（/api/v1/album/{id}）。实测该接口的歌曲在顶层 songs 中（album.songs 可能为空数组），
    /// 字段为现代格式 ar/al/dt，可直接交给 <see cref="NormalizeTrack"/>。专辑不存在（404）时返回空列表。
    /// </summary>
    private async Task<IReadOnlyList<NetEaseTrack>> FetchAlbumSongsAsync(long albumId, CancellationToken ct)
    {
        var path = "/api/v1/album/" + albumId.ToString(CultureInfo.InvariantCulture);
        var root = await _transport.PostAsync(path, new Dictionary<string, object?>(), ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 404) return Array.Empty<NetEaseTrack>();
        EnsureSuccess(root, "获取专辑详情");

        var songs = NetEaseJson.GetArray(root, "songs");
        if (songs is null && NetEaseJson.GetObject(root, "album") is { } album)
            songs = NetEaseJson.GetArray(album, "songs");
        return NormalizeTracks(songs);
    }

    private static IReadOnlyList<NetEaseTrack> NormalizeTracks(JsonElement? array)
    {
        if (array is not { } items) return Array.Empty<NetEaseTrack>();
        var tracks = new List<NetEaseTrack>();
        foreach (var item in items.EnumerateArray())
        {
            var track = NormalizeTrack(item);
            if (track is not null) tracks.Add(track);
        }
        return tracks;
    }

    private static IReadOnlyList<NetEasePlaylist> NormalizePlaylists(JsonElement? array)
    {
        if (array is not { } items) return Array.Empty<NetEasePlaylist>();
        var playlists = new List<NetEasePlaylist>();
        foreach (var item in items.EnumerateArray())
        {
            var playlist = NormalizePlaylist(item);
            if (playlist is not null) playlists.Add(playlist);
        }
        return playlists;
    }

    /// <summary>
    /// 归一化歌单：兼容 coverImgUrl/picUrl/coverUrl、trackCount/songCount、creator.nickname/creatorName，
    /// 以及 subscribed 与 specialType（缺失时为 false / 0）。
    /// </summary>
    private static NetEasePlaylist? NormalizePlaylist(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = NetEaseJson.GetLong(item, "id", "playlistId");
        if (id == 0) return null;

        var creator = NetEaseJson.GetObject(item, "creator");
        var creatorName = (creator is { } c ? NetEaseJson.GetString(c, "nickname") : null)
            ?? NetEaseJson.GetString(item, "creatorName")
            ?? "";
        var cover = NetEaseJson.GetString(item, "coverImgUrl", "picUrl", "coverUrl") ?? "";
        var trackCount = NetEaseJson.GetLong(item, "trackCount", "songCount");
        if (trackCount > int.MaxValue) trackCount = int.MaxValue;

        return new NetEasePlaylist
        {
            Id = id,
            Name = NetEaseJson.GetString(item, "name") ?? "未命名歌单",
            CoverUrl = NetEaseJson.NormalizeHttpsUrl(cover),
            TrackCount = (int)Math.Max(0, trackCount),
            CreatorName = creatorName,
            Subscribed = NetEaseJson.GetBool(item, "subscribed"),
            SpecialType = NetEaseJson.GetInt(item, "specialType") ?? 0,
        };
    }
}

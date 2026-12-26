using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ZecClient;

sealed class Collectible(int id, int? rank, string lineage, string traits, long? listing,
    long? ask, long? bid, long? last, bool auction, bool pending) : INotifyPropertyChanged
{
    internal int Id => id;
    internal DateTimeOffset? ListedAt { get; init; }
    internal string Traits => traits;
    internal long? Listing => listing;
    internal long? Ask => ask;
    internal long? Bid => bid;
    internal long? Last => last;
    public string Lineage => lineage;
    public BitmapSource? Art { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Paint(BitmapSource? image)
    {
        Art = image;
        PropertyChanged?.Invoke(this, new(nameof(Art)));
    }

    internal bool Available => Ask.HasValue && Listing.HasValue && !auction && !pending;
    internal static string Price(long? amount) => amount is long value
        ? (value / 100000000m).ToString("0.########", CultureInfo.InvariantCulture) : "·";
    public string Caption => $"zkSNARK {Number}   /   {Lineage}   /   {Offer}" + (Available ? " ZEC" : "");
    public string Number => "#" + Id.ToString(CultureInfo.InvariantCulture);
    public string Rarity => rank?.ToString("N0", CultureInfo.InvariantCulture) ?? "·";
    public string Offer => pending ? "Pending" : auction ? "Auction" : Available ? Price(Ask) : "Off market";
}

sealed record CollectionBook(DateTimeOffset At, Collectible[] Items, int Listed)
{
    internal Collectible[] Recent { get; } = Items.OrderByDescending(i => i.Available)
        .ThenByDescending(i => i.ListedAt).ThenByDescending(i => i.Listing).ToArray();
    internal bool Current(DateTimeOffset now) => At >= now.AddMinutes(-3) && At <= now.AddMinutes(1);
    internal bool Matches(Collectible item, DateTimeOffset now) => Current(now) && item.Available &&
        Items.Any(v => v.Id == item.Id && v.Available && v.Listing == item.Listing && v.Ask == item.Ask);
}

sealed partial class PublicData
{
    internal const string CollectionUrl = "https://zilkroad.com/api/market/tokens";
    const int MaxBook = 6 * 1024 * 1024;
    const int MaxItems = 20000;

    // Read only display and listing data. A full JSON document also indexes
    // every unused property for thousands of items.
    sealed record MarketBook(DateTimeOffset At, int Supply, int Minted, int Purged, MarketItem[] Tokens);
    sealed class MarketItem
    {
        public required int Id { get; init; }
        public required bool Purged { get; init; }
        // Purged items may omit all remaining fields. Missing and null differ for live items.
        public int? Rank { get; init; } = 0;
        public bool? Listed { get; init; }
        public bool? Auction { get; init; }
        public bool? Buying { get; init; }
        public string? Ask { get; init; } = "";
        public string? Bid { get; init; } = "";
        public string? Last { get; init; } = "";
        public long? ListingId { get; init; }
        public DateTimeOffset? ListedAt { get; init; }
        public MarketTraits? Traits { get; init; }
    }

    sealed class MarketTraits
    {
        [JsonPropertyName("Lineage")] public required string Lineage { get; init; }
        [JsonPropertyName("Skin")] public required string Skin { get; init; }
        [JsonPropertyName("Eyes")] public required string Eyes { get; init; }
        [JsonPropertyName("Head")] public required string Head { get; init; }
        [JsonPropertyName("Accessory")] public required string Accessory { get; init; }
    }

    static readonly JsonSerializerOptions CollectionOptions = new()
    {
        AllowDuplicateProperties = false, MaxDepth = 10, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    static long? Price(string? text) => text == null ? null : InvoiceTerms.ParseAmount(text);

    static string Trait(string text)
    {
        if (text is not { Length: > 0 and <= 32 } || text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-')))
            throw new InvalidDataException();
        return text;
    }

    internal static CollectionBook ParseCollection(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = JsonSerializer.Deserialize<MarketBook>(bytes.Span, CollectionOptions) ?? throw new InvalidDataException();
        int count = page.Tokens.Length, supply = page.Supply;
        var at = page.At;
        if (count is < 1 or > MaxItems || count != page.Minted ||
            supply < 1 || supply > count || count - supply != page.Purged)
            throw new InvalidDataException();
        var ids = new HashSet<int>(count);
        var items = new List<Collectible>(supply);
        int listed = 0;
        foreach (var row in page.Tokens)
        {
            token.ThrowIfCancellationRequested();
            if (row == null || row.Id is < 1 or > 999999 || !ids.Add(row.Id)) throw new InvalidDataException();
            if (row.Purged) continue;
            var ask = Price(row.Ask);
            if (row.Listed is not bool sale || sale != ask.HasValue || sale && row.ListingId is null or <= 0 ||
                row.Rank is <= 0 or > MaxItems || row.Traits is not { } traits ||
                row.Auction is not bool auction || row.Buying is not bool pending)
                throw new InvalidDataException();
            string lineage = Trait(traits.Lineage);
            string attributes = $"{lineage}   /   {Trait(traits.Skin)}   /   {Trait(traits.Eyes)}\n" +
                $"{Trait(traits.Head)}   /   {Trait(traits.Accessory)}";
            var item = new Collectible(row.Id, row.Rank, lineage, attributes, sale ? row.ListingId : null,
                ask, Price(row.Bid), Price(row.Last), auction, pending) {
                ListedAt = sale && row.ListedAt > DateTimeOffset.UnixEpoch && row.ListedAt <= at ? row.ListedAt : null
            };
            if (item.Available) listed++;
            items.Add(item);
        }
        if (items.Count != supply) throw new InvalidDataException();
        // Sort once off the dispatcher. Local searches keep the original order.
        var sorted = items.OrderBy(v => v.Available ? v.Ask!.Value : long.MaxValue).ThenBy(v => v.Id).ToArray();
        var book = new CollectionBook(at, sorted, listed);
        if (!book.Current(DateTimeOffset.UtcNow)) throw new InvalidDataException();
        return book;
    }

    internal async Task<CollectionBook> ReadCollection(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CollectionUrl);
        request.Headers.AcceptEncoding.ParseAdd("br");
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var content = response.Content;
        if (content.Headers.ContentType?.MediaType != "application/json") throw new InvalidDataException();
        await content.LoadIntoBufferAsync(MaxBook, token).ConfigureAwait(false);
        byte[] body = await content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            if (content.Headers.ContentEncoding.Count == 0) return ParseCollection(body, token);
            if (content.Headers.ContentEncoding.Single() != "br") throw new InvalidDataException();
            var unpacked = ArrayPool<byte>.Shared.Rent(MaxBook);
            try
            {
                if (!BrotliDecoder.TryDecompress(body, unpacked.AsSpan(0, MaxBook), out int length))
                    throw new InvalidDataException();
                return ParseCollection(unpacked.AsMemory(0, length), token);
            }
            finally { ArrayPool<byte>.Shared.Return(unpacked, clearArray: true); }
        }, token).ConfigureAwait(false);
    }

    internal async Task<BitmapSource> ReadPortrait(int id, CancellationToken token)
    {
        if (id is < 1 or > 999999) throw new InvalidDataException();
        var url = FormattableString.Invariant($"https://zilkroad.com/api/art/{id}");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "image/png") throw new InvalidDataException();
        await response.Content.LoadIntoBufferAsync(256 * 1024, token).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
                !bytes.AsSpan(12,4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 1024 ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 1024)
                throw new InvalidDataException();
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = 156;
            image.DecodePixelHeight = 156;
            image.EndInit();
            image.Freeze();
            return (BitmapSource)image;
        }, token).ConfigureAwait(false);
    }
}

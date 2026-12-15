using System.Text;
using BoardSync;
using BoardSync.PublicDTOs;
using BoardSync.Storage;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi272 1.5: the storage contract the board sync talks to, run against a SharePoint folder (a fake site here: no network, no browser session, no real tenant).
/// Objects are files whose version is the file's ETag; the manifest is the one item of a list, swapped with If-Match. The same cases the S3 provider was held to.
/// </summary>
public sealed class StoringBoardFilesInSharePointTests
{
    private sealed class Store : IDisposable
    {
        public FakeSharePoint Fake { get; } = new();
        public SharePointStorage Sp { get; }
        public IBoardStorage Storage => Sp;
        public List<TimeSpan> Waits { get; } = [];
        public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

        public Store(FakeSharePoint? fake = null)
        {
            if (fake is not null) Fake = fake;
            Sp = new SharePointStorage(FakeSharePoint.Site, FakeSharePoint.Folder, null, Fake)
            {
                Delay = (span, _) => { Waits.Add(span); return Task.CompletedTask; },      // a throttled request is not really waited for
                Clock = () => Now,
            };
        }

        public int Calls(string startsWith, string contains) => Fake.Log.Count(l => l.StartsWith(startsWith, StringComparison.Ordinal) && l.Contains(contains, StringComparison.Ordinal));

        public void Dispose() => Sp.Dispose();
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static string Text(StoredFile? file) => Encoding.UTF8.GetString(file!.Bytes);

    // ---- objects -----------------------------------------------------------------------------------------------------------------------------

    [Fact(DisplayName = "An object put into SharePoint reads back with its file version, and a missing object reads as not there")]
    public async Task PutAndGetAnObject()
    {
        using Store store = new();

        PutResult put = await store.Storage.Put("objects/ab/abcdef", Bytes("{\"a\":1}"), PutCondition.OnlyIfAbsent);
        StoredFile? read = await store.Storage.Get("objects/ab/abcdef");

        Assert.True(put.Written);
        Assert.False(string.IsNullOrEmpty(put.Version));
        Assert.Equal("{\"a\":1}", Text(read));
        Assert.Equal(put.Version, read!.Version);
        Assert.Null(await store.Storage.Get("objects/ab/nothing"));
        Assert.True(store.Storage.ConditionalWrites);
        Assert.Equal([FakeSharePoint.Folder + "/objects/ab/abcdef"], store.Fake.FilePaths);
    }

    [Fact(DisplayName = "An object put into a folder that is not there makes the folders, once")]
    public async Task NestedFoldersAreMade()
    {
        using Store store = new();

        await store.Storage.Put("objects/ab/one", Bytes("1"), PutCondition.OnlyIfAbsent);
        await store.Storage.Put("objects/ab/two", Bytes("2"), PutCondition.OnlyIfAbsent);
        await store.Storage.Put("top", Bytes("3"), PutCondition.OnlyIfAbsent);

        Assert.Contains(FakeSharePoint.Folder, store.Fake.Folders);
        Assert.Contains(FakeSharePoint.Folder + "/objects", store.Fake.Folders);
        Assert.Contains(FakeSharePoint.Folder + "/objects/ab", store.Fake.Folders);
        Assert.Equal(3, store.Calls("POST", "/Folders/add("));            // the base, objects and objects/ab: not again for the second file
    }

    [Fact(DisplayName = "A file that changes gets a new version, and the version on a read is the one in the file's metadata")]
    public async Task VersionFollowsTheFile()
    {
        using Store store = new();
        string first = (await store.Storage.Put("objects/ab/abc", Bytes("one"), PutCondition.Always)).Version!;

        string second = (await store.Storage.Put("objects/ab/abc", Bytes("two"), PutCondition.Always)).Version!;
        StoredFile? read = await store.Storage.Get("objects/ab/abc");

        Assert.NotEqual(first, second);
        Assert.Equal(("two", second), (Text(read), read!.Version));
    }

    [Fact(DisplayName = "A put that must not overwrite succeeds once and is refused the second time")]
    public async Task OnlyIfAbsent()
    {
        using Store store = new();

        PutResult first = await store.Storage.Put("objects/ab/abc", Bytes("first"), PutCondition.OnlyIfAbsent);
        PutResult second = await store.Storage.Put("objects/ab/abc", Bytes("second"), PutCondition.OnlyIfAbsent);

        Assert.True(first.Written);
        Assert.False(second.Written);
        Assert.Equal("first", Text(await store.Storage.Get("objects/ab/abc")));
    }

    [Fact(DisplayName = "A read with the current version of an object answers not modified, and with an old one returns the new bytes")]
    public async Task ObjectReadIfChanged()
    {
        using Store store = new();
        string first = (await store.Storage.Put("objects/ab/abc", Bytes("one"), PutCondition.Always)).Version!;

        StoredFile? same = await store.Storage.GetIfChanged("objects/ab/abc", first);
        store.Fake.OtherWriterSetsFile(FakeSharePoint.Folder + "/objects/ab/abc", Bytes("two"));
        StoredFile? changed = await store.Storage.GetIfChanged("objects/ab/abc", first);

        Assert.True(same!.IsNotModified);
        Assert.False(changed!.IsNotModified);
        Assert.Equal("two", Text(changed));
        Assert.NotEqual(first, changed.Version);
        Assert.Null(await store.Storage.GetIfChanged("objects/ab/nothing", first));
    }

    [Fact(DisplayName = "A put for a version of an object that is no longer current is refused")]
    public async Task ObjectOnlyIfVersion()
    {
        using Store store = new();
        string old = (await store.Storage.Put("objects/ab/abc", Bytes("v1"), PutCondition.Always)).Version!;
        string current = (await store.Storage.Put("objects/ab/abc", Bytes("v2"), PutCondition.Always)).Version!;

        PutResult stale = await store.Storage.Put("objects/ab/abc", Bytes("stale"), PutCondition.OnlyIfVersion(old));
        PutResult missing = await store.Storage.Put("objects/ab/other", Bytes("x"), PutCondition.OnlyIfVersion(old));
        PutResult fresh = await store.Storage.Put("objects/ab/abc", Bytes("v3"), PutCondition.OnlyIfVersion(current));

        Assert.False(stale.Written);
        Assert.False(missing.Written);
        Assert.True(fresh.Written);
        Assert.Equal("v3", Text(await store.Storage.Get("objects/ab/abc")));
    }

    [Fact(DisplayName = "Listing a prefix returns every object under it, in sub-folders too, with its version")]
    public async Task ListPrefix()
    {
        using Store store = new();
        Dictionary<string, string> expected = [];
        for (int i = 0; i < 7; i++)
        {
            string path = $"objects/{i % 3:x2}/{i:x2}file{i}";
            expected[path] = (await store.Storage.Put(path, Bytes("content " + i), PutCondition.OnlyIfAbsent)).Version!;
        }
        string manifest = (await store.Storage.Put("manifest.json", Bytes("m"), PutCondition.Always)).Version!;
        await store.Storage.Put("objectsx/not-under-it", Bytes("n"), PutCondition.Always);

        IReadOnlyList<StoredEntry> objects = await store.Storage.List("objects/");
        IReadOnlyList<StoredEntry> everything = await store.Storage.List("");
        IReadOnlyList<StoredEntry> partial = await store.Storage.List("objects/01/");
        IReadOnlyList<StoredEntry> partialName = await store.Storage.List("objects/01/0");
        IReadOnlyList<StoredEntry> none = await store.Storage.List("nothing/");

        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), objects.OrderBy(e => e.Path, StringComparer.Ordinal).Select(e => KeyValuePair.Create(e.Path, e.Version)));
        Assert.Equal(9, everything.Count);
        Assert.Equal(manifest, everything.Single(e => e.Path == "manifest.json").Version);
        Assert.Equal(expected.Keys.Where(k => k.StartsWith("objects/01/")).Order(StringComparer.Ordinal), partial.Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.All(partialName, e => Assert.StartsWith("objects/01/0", e.Path));
        Assert.Empty(none);
        Assert.Empty(await store.Storage.List("objects/ff/"));
    }

    [Fact(DisplayName = "Deleting removes the file, and deleting what is not there is not an error")]
    public async Task Delete()
    {
        using Store store = new();
        await store.Storage.Put("objects/ab/abc", Bytes("x"), PutCondition.Always);
        await store.Storage.Put("manifest.json", Bytes("m"), PutCondition.Always);

        await store.Storage.Delete("objects/ab/abc");
        await store.Storage.Delete("objects/ab/abc");
        await store.Storage.Delete("never/existed");
        await store.Storage.Delete("manifest.json");
        await store.Storage.Delete("manifest.json");

        Assert.Null(await store.Storage.Get("objects/ab/abc"));
        Assert.Null(await store.Storage.Get("manifest.json"));
        Assert.Empty(await store.Storage.List(""));
    }

    [Fact(DisplayName = "An object streams into its destination, and a missing one writes nothing")]
    public async Task GetToStreams()
    {
        using Store store = new();
        await store.Storage.Put("objects/ab/abcdef", Bytes("streamed content"), PutCondition.Always);
        using MemoryStream sink = new();

        Assert.True(await store.Storage.GetTo("objects/ab/abcdef", sink));
        Assert.False(await store.Storage.GetTo("objects/ab/missing", sink));

        Assert.Equal("streamed content", Encoding.UTF8.GetString(sink.ToArray()));
    }

    [Fact(DisplayName = "Names with spaces and non-ASCII letters are stored and listed as given")]
    public async Task NamesAreEncoded()
    {
        using Store store = new();

        await store.Storage.Put("notes/my note (1) é+&=.md", Bytes("x"), PutCondition.Always);
        IReadOnlyList<StoredEntry> listed = await store.Storage.List("notes/my note");

        Assert.Equal([FakeSharePoint.Folder + "/notes/my note (1) é+&=.md"], store.Fake.FilePaths);
        Assert.Equal(["notes/my note (1) é+&=.md"], listed.Select(e => e.Path));
        Assert.Equal("x", Text(await store.Storage.Get("notes/my note (1) é+&=.md")));
    }

    [Fact(DisplayName = "Paths that climb out of the storage are refused")]
    public async Task ClimbingPaths()
    {
        using Store store = new();

        foreach (string path in new[] { "../outside.txt", "objects/../../outside.txt", "/absolute.txt", "C:/drive.txt", "back\\slash.txt", "", "a//b" })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.Storage.Get(path));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.Storage.Put(path, Bytes("x"), PutCondition.Always));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.Storage.Delete(path));
        }
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.Storage.List("../"));
        Assert.Empty(store.Fake.Log);
    }

    // ---- the manifest ------------------------------------------------------------------------------------------------------------------------

    [Fact(DisplayName = "The first write of the manifest makes the list, its text column and the one item, and later writes reuse them")]
    public async Task ManifestIsProvisioned()
    {
        using Store store = new();
        Assert.Null(await store.Storage.Get("manifest.json"));
        Assert.False(store.Fake.ListExists);                // reading makes nothing

        PutResult put = await store.Storage.Put("manifest.json", Bytes("{\"a\":1}"), PutCondition.Always);
        using Store another = new(store.Fake);              // a second computer
        PutResult again = await another.Storage.Put("manifest.json", Bytes("{\"a\":2}"), PutCondition.Always);

        Assert.True(put.Written);
        Assert.True(again.Written);
        Assert.True(store.Fake.ListExists);
        Assert.True(store.Fake.ColumnExists);
        Assert.Equal(1, store.Fake.ItemCount);
        Assert.Equal("{\"a\":2}", store.Fake.ManifestText);
        Assert.Equal(1, store.Fake.Log.Count(l => l == "POST /sites/Team/_api/web/lists"));
        Assert.Equal(1, store.Calls("POST", "/Fields/createfieldasxml"));
    }

    [Fact(DisplayName = "The manifest column is provisioned through a filter, not getbyinternalnameortitle (which answers 400, not 404, for a missing column)")]
    public async Task MissingColumnFoundByFilter()
    {
        using Store store = new();   // the fake answers getbyinternalnameortitle with 400 for a missing column, as the real site does

        PutResult put = await store.Storage.Put("manifest.json", Bytes("{\"a\":1}"), PutCondition.Always);

        Assert.True(put.Written);                                   // provisioning did not choke on the 400 a missing column gives
        Assert.True(store.Fake.ColumnExists);
        Assert.Equal(1, store.Calls("POST", "/Fields/createfieldasxml"));
        Assert.DoesNotContain(store.Fake.Log, l => l.Contains("getbyinternalnameortitle", StringComparison.Ordinal));   // a revert to it would 400 and skip the column
        Assert.Contains(store.Fake.Log, l => l.StartsWith("GET", StringComparison.Ordinal) && l.Contains("/Fields?", StringComparison.Ordinal) && l.Contains("$filter", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "The manifest reads back with the item's version, and a manifest that is not there reads as not there")]
    public async Task ManifestPutAndGet()
    {
        using Store store = new();

        PutResult put = await store.Storage.Put("manifest.json", Bytes("{\"a\":1,\"text\":\"line\\nbreak é\"}"), PutCondition.Always);
        StoredFile? read = await store.Storage.Get("manifest.json");

        Assert.False(string.IsNullOrEmpty(put.Version));
        Assert.Equal("{\"a\":1,\"text\":\"line\\nbreak é\"}", Text(read));
        Assert.Equal(put.Version, read!.Version);
        Assert.Null(await new Store().Storage.Get("manifest.json"));
    }

    [Fact(DisplayName = "A manifest written without an ETag in SharePoint's answer still gets its version")]
    public async Task ManifestVersionWithoutEtagHeader()
    {
        using Store store = new(new FakeSharePoint { MergeReturnsEtag = false });
        await store.Storage.Put("manifest.json", Bytes("one"), PutCondition.Always);

        PutResult put = await store.Storage.Put("manifest.json", Bytes("two"), PutCondition.Always);

        Assert.Equal((await store.Storage.Get("manifest.json"))!.Version, put.Version);
    }

    [Fact(DisplayName = "A manifest read with the current version answers not modified, with an old one returns the new bytes")]
    public async Task ManifestReadIfChanged()
    {
        using Store store = new();
        string first = (await store.Storage.Put("manifest.json", Bytes("one"), PutCondition.Always)).Version!;

        StoredFile? same = await store.Storage.GetIfChanged("manifest.json", first);
        store.Fake.OtherWriterSetsManifest("two");
        StoredFile? changed = await store.Storage.GetIfChanged("manifest.json", first);
        StoredFile? fromNothing = await store.Storage.GetIfChanged("manifest.json", null);

        Assert.True(same!.IsNotModified);
        Assert.False(changed!.IsNotModified);
        Assert.Equal("two", Text(changed));
        Assert.NotEqual(first, changed.Version);
        Assert.Equal("two", Text(fromNothing));
        Assert.Null(await new Store().Storage.GetIfChanged("manifest.json", first));
    }

    [Fact(DisplayName = "A manifest put for a version that is no longer current is refused and leaves the newer content")]
    public async Task ManifestCompareAndSwap()
    {
        using Store store = new();
        string old = (await store.Storage.Put("manifest.json", Bytes("v1"), PutCondition.Always)).Version!;
        string current = (await store.Storage.Put("manifest.json", Bytes("v2"), PutCondition.Always)).Version!;

        PutResult stale = await store.Storage.Put("manifest.json", Bytes("from a stale reader"), PutCondition.OnlyIfVersion(old));
        Assert.False(stale.Written);
        Assert.Equal("v2", store.Fake.ManifestText);
        PutResult fresh = await store.Storage.Put("manifest.json", Bytes("v3"), PutCondition.OnlyIfVersion(current));

        Assert.True(fresh.Written);
        StoredFile? after = await store.Storage.Get("manifest.json");
        Assert.Equal(("v3", fresh.Version), (Text(after), after!.Version));
        Assert.NotEqual(current, fresh.Version);
        Assert.Equal(1, store.Fake.ItemCount);
    }

    [Fact(DisplayName = "A manifest put against a manifest that is not there is refused and makes nothing")]
    public async Task ManifestCompareAndSwapWithoutManifest()
    {
        using Store store = new();

        PutResult result = await store.Storage.Put("manifest.json", Bytes("x"), PutCondition.OnlyIfVersion("\"3\""));

        Assert.False(result.Written);
        Assert.False(store.Fake.ListExists);
    }

    [Fact(DisplayName = "A manifest put after another computer wrote is refused with the 412 answer, not turned into an error")]
    public async Task ManifestWrittenByAnotherComputer()
    {
        using Store store = new();
        string mine = (await store.Storage.Put("manifest.json", Bytes("mine"), PutCondition.Always)).Version!;
        store.Fake.OtherWriterSetsManifest("theirs");

        PutResult result = await store.Storage.Put("manifest.json", Bytes("mine, again"), PutCondition.OnlyIfVersion(mine));

        Assert.False(result.Written);
        Assert.Equal("theirs", store.Fake.ManifestText);
    }

    [Fact(DisplayName = "A manifest put that must not overwrite succeeds once and is refused the second time")]
    public async Task ManifestOnlyIfAbsent()
    {
        using Store store = new();

        PutResult first = await store.Storage.Put("manifest.json", Bytes("first"), PutCondition.OnlyIfAbsent);
        PutResult second = await store.Storage.Put("manifest.json", Bytes("second"), PutCondition.OnlyIfAbsent);

        Assert.True(first.Written);
        Assert.False(second.Written);
        Assert.Equal("first", store.Fake.ManifestText);
    }

    [Theory(DisplayName = "Two computers creating the manifest at once leave one item, the first one's")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManifestCreatedByTwoAtOnce(bool onlyIfAbsent)
    {
        using Store store = new();
        store.Fake.RivalCreatesFirst = true;

        PutResult result = await store.Storage.Put("manifest.json", Bytes("{\"from\":\"me\"}"), onlyIfAbsent ? PutCondition.OnlyIfAbsent : PutCondition.Always);

        Assert.Equal(1, store.Fake.ItemCount);
        Assert.Equal(!onlyIfAbsent, result.Written);
        Assert.Equal(onlyIfAbsent ? "{\"from\":\"the rival\"}" : "{\"from\":\"me\"}", store.Fake.ManifestText);
    }

    // ---- limits ------------------------------------------------------------------------------------------------------------------------------

    [Fact(DisplayName = "A manifest over the manifest cap is refused before anything is sent")]
    public async Task ManifestOverTheCap()
    {
        using Store store = new();

        BoardStorageException e = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Put("manifest.json", new byte[StorageLimits.ManifestMax + 1], PutCondition.Always));

        Assert.True(e.IsTooLarge);
        Assert.Empty(store.Fake.Log);
    }

    [Fact(DisplayName = "A manifest too long for a list column is refused in words, and one at the limit goes through")]
    public async Task ManifestOverTheColumn()
    {
        using Store store = new();
        string atLimit = new('a', SharePointStorage.ManifestMaxChars);

        BoardStorageException e = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Put("manifest.json", Bytes(atLimit + "a"), PutCondition.Always));
        PutResult ok = await store.Storage.Put("manifest.json", Bytes(atLimit), PutCondition.Always);

        Assert.Contains("list column", e.Message);
        Assert.Contains("63,000", e.Message);
        Assert.True(ok.Written);
        Assert.Equal(atLimit, Text(await store.Storage.Get("manifest.json")));
    }

    [Fact(DisplayName = "An object over the object cap is refused on a read, whole or streamed, and nothing is written to the destination")]
    public async Task ObjectOverTheCap()
    {
        using Store store = new();
        await store.Storage.Put("objects/ab/abcdef", new byte[3000], PutCondition.Always);
        using MemoryStream sink = new();

        using (StorageLimits.OverrideObjectMax(1000))
        {
            BoardStorageException whole = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Get("objects/ab/abcdef"));
            BoardStorageException streamed = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.GetTo("objects/ab/abcdef", sink));
            Assert.True(whole.IsTooLarge);
            Assert.True(streamed.IsTooLarge);
        }

        Assert.Equal(0, sink.Length);
        Assert.Equal(3000, (await store.Storage.Get("objects/ab/abcdef"))!.Bytes.Length);       // within the normal cap again
    }

    // ---- the request digest ------------------------------------------------------------------------------------------------------------------

    [Fact(DisplayName = "One request digest serves every write until it is about to run out, then a new one is fetched")]
    public async Task DigestIsKept()
    {
        using Store store = new();

        await store.Storage.Put("objects/ab/one", Bytes("1"), PutCondition.Always);
        await store.Storage.Put("objects/ab/two", Bytes("2"), PutCondition.Always);
        await store.Storage.Delete("objects/ab/two");
        await store.Storage.Get("objects/ab/one");
        Assert.Equal(1, store.Fake.DigestsIssued);

        store.Now += TimeSpan.FromMinutes(26);
        await store.Storage.Put("objects/ab/three", Bytes("3"), PutCondition.Always);

        Assert.Equal(2, store.Fake.DigestsIssued);
    }

    [Fact(DisplayName = "Reads alone fetch no digest")]
    public async Task ReadsNeedNoDigest()
    {
        using Store store = new();

        await store.Storage.Get("objects/ab/one");
        await store.Storage.List("");

        Assert.Equal(0, store.Fake.DigestsIssued);
    }

    [Fact(DisplayName = "A write refused because the digest is no longer good fetches a new digest once and goes through")]
    public async Task DigestIsFetchedAgainOnA403()
    {
        using Store store = new();
        await store.Storage.Put("objects/ab/one", Bytes("1"), PutCondition.Always);
        store.Fake.ExpireDigests();

        PutResult put = await store.Storage.Put("objects/ab/two", Bytes("2"), PutCondition.OnlyIfAbsent);

        Assert.True(put.Written);
        Assert.Equal(2, store.Fake.DigestsIssued);
        Assert.Equal("2", Text(await store.Storage.Get("objects/ab/two")));
    }

    [Fact(DisplayName = "A digest that is refused again right after a new one is not tried for ever")]
    public async Task DigestRetryIsBounded()
    {
        using Store store = new();
        store.Fake.RejectEveryDigest = true;

        BoardStorageException e = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Put("objects/ab/one", Bytes("1"), PutCondition.Always));

        Assert.Contains("403", e.Message);
        Assert.Equal(2, store.Fake.DigestsIssued);
    }

    // ---- throttling and failures ---------------------------------------------------------------------------------------------------------------

    [Fact(DisplayName = "A throttled request waits as long as SharePoint says and is sent again")]
    public async Task ThrottlingIsWaitedOut()
    {
        using Store store = new();
        store.Fake.Throttle(2, 7);

        PutResult put = await store.Storage.Put("objects/ab/one", Bytes("1"), PutCondition.OnlyIfAbsent);

        Assert.True(put.Written);
        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7)], store.Waits);
        Assert.Equal("1", Text(await store.Storage.Get("objects/ab/one")));
    }

    [Fact(DisplayName = "A storage that keeps throttling is given up on with a message, after a few waits")]
    public async Task ThrottlingIsBounded()
    {
        using Store store = new();
        store.Fake.Throttle(1000, 1);

        BoardStorageException e = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Get("objects/ab/one"));

        Assert.Contains("throttling", e.Message);
        Assert.InRange(store.Waits.Count, 1, 10);
    }

    [Fact(DisplayName = "A refused sign-in is reported as an error a person can act on, not as a missing file")]
    public async Task RefusedSession()
    {
        using Store store = new();
        store.Fake.RefuseEverything = true;

        BoardStorageException read = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Get("objects/ab/one"));
        BoardStorageException write = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Put("objects/ab/one", Bytes("x"), PutCondition.Always));
        BoardStorageException manifest = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Get("manifest.json"));
        BoardStorageException list = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.List(""));

        foreach (BoardStorageException error in new[] { read, write, manifest, list })
        {
            Assert.Contains("403", error.Message);
            Assert.Contains("Sign in", error.Message);
            Assert.Contains(FakeSharePoint.Site, error.Message);
            Assert.True(error.SignInExpired);   // the sync drops the session and asks to sign in again
        }
    }

    [Fact(DisplayName = "An expired sign-in that redirects to a login page is reported as one, and the redirect is not followed")]
    public async Task ExpiredSessionRedirects()
    {
        using Store store = new(new FakeSharePoint { RedirectEverything = true });

        BoardStorageException e = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Get("objects/ab/one"));

        Assert.Contains("sign", e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(e.SignInExpired);
        Assert.Single(store.Fake.Log);
    }

    [Fact(DisplayName = "A site that cannot be reached is reported with its address")]
    public async Task Unreachable()
    {
        using Store store = new(new FakeSharePoint { OfflineMode = true });

        BoardStorageException e = await Assert.ThrowsAsync<BoardStorageException>(() => store.Storage.Get("objects/ab/one"));

        Assert.Contains(FakeSharePoint.Site, e.Message);
        Assert.Contains("network", e.Message);
        Assert.False(e.SignInExpired);   // offline is not a sign-in problem: no prompt to sign in
    }

    [Fact(DisplayName = "Test connection writes, reads back and removes a probe, and says what failed when SharePoint refuses")]
    public async Task TestConnection()
    {
        using Store store = new();

        (bool ok, string message) = await BoardSyncApi.TestConnection(store.Storage);
        Assert.True(ok, message);
        Assert.Empty(await store.Storage.List(""));          // the probe is gone

        store.Fake.RefuseEverything = true;
        (bool refusedOk, string refusedMessage) = await BoardSyncApi.TestConnection(store.Storage);

        Assert.False(refusedOk);
        Assert.Contains("refused", refusedMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "The storage made through the API behaves as the one made directly")]
    public async Task FactoryBuildsAStorage()
    {
        FakeSharePoint fake = new();
        IBoardStorage storage = BoardSyncApi.SharePointStorage(FakeSharePoint.Site + "/", FakeSharePoint.Folder + "/", null, fake);

        await storage.Put("objects/ab/abc", Bytes("x"), PutCondition.OnlyIfAbsent);
        await storage.Put("manifest.json", Bytes("m"), PutCondition.Always);

        Assert.Equal("x", Text(await storage.Get("objects/ab/abc")));
        Assert.Equal("m", fake.ManifestText);
        Assert.True(storage.ConditionalWrites);
    }

    [Theory(DisplayName = "A site address or folder that cannot be used is refused in words before anything is sent")]
    [InlineData("not an address", FakeSharePoint.Folder)]
    [InlineData("ftp://example.sharepoint.com/sites/Team", FakeSharePoint.Folder)]
    [InlineData("http://example.sharepoint.com/sites/Team", FakeSharePoint.Folder)]
    [InlineData("https://someone:secret@example.sharepoint.com/sites/Team", FakeSharePoint.Folder)]
    [InlineData("https://example.sharepoint.com/sites/Team?x=1", FakeSharePoint.Folder)]
    [InlineData(FakeSharePoint.Site, "")]
    [InlineData(FakeSharePoint.Site, "/")]
    [InlineData(FakeSharePoint.Site, "/sites/Other/Shared Documents/rtm")]
    [InlineData(FakeSharePoint.Site, "/sites/Team/Shared Documents/../../Other")]
    public void BadAddresses(string site, string folder)
    {
        FakeSharePoint fake = new();

        BoardStorageException e = Assert.Throws<BoardStorageException>(() => new SharePointStorage(site, folder, null, fake));

        Assert.False(string.IsNullOrWhiteSpace(e.Message));
        Assert.DoesNotContain("secret", e.Message);
        Assert.Empty(fake.Log);
    }
}

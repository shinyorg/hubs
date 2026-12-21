using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shiny.UniversalHubs.SourceGenerators;

namespace Shiny.UniversalHubs.Tests;

public class GeneratorTests
{
    static (IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<string> Sources) Run(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(x => MetadataReference.CreateFromFile(x))
            .Concat([
                MetadataReference.CreateFromFile(typeof(UniversalHubContractAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UniversalHub<>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(HubProxy).Assembly.Location)
            ]);

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "GenTest",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        var driver = CSharpGeneratorDriver.Create([new UniversalHubGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        var all = diagnostics.Concat(output.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error)).ToList();
        var sources = driver.GetRunResult().GeneratedTrees.Select(x => x.ToString()).ToList();
        return (all, sources);
    }


    const string Usings = "using System; using System.Threading; using System.Threading.Tasks; using System.Collections.Generic; using Shiny.UniversalHubs;\n";


    [Fact]
    public void ValidHubCompilesClean()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            [UniversalHubContract] public interface IChat { Task<int> Send(string text); IAsyncEnumerable<string> Feed(CancellationToken ct); event Action<string> Said; }
            public class ChatHub : UniversalHub<IChat>
            {
                public Task<int> Send(string text) => Task.FromResult(text.Length);
                public IAsyncEnumerable<string> Feed(CancellationToken ct) => throw new NotImplementedException();
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains(sources, x => x.Contains("class ChatClient"));
        Assert.Contains(sources, x => x.Contains("class ChatPushExtensions"));
        Assert.Contains(sources, x => x.Contains("Demo_ChatHub_HubDispatcher"));
    }


    [Fact]
    public void TheHubsConstructorCallIsGenerated()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            [UniversalHubContract] public interface IChat { Task Send(string text); }
            public interface IStore;
            public class ChatHub(IStore store, IStore? maybe = null, int size = 5, DayOfWeek day = DayOfWeek.Friday) : UniversalHub<IChat>
            {
                public ChatHub() : this(null!) { }
                public Task Send(string text) => Task.FromResult((store, maybe, size, day));
            }
            """);

        Assert.Empty(diagnostics);
        var dispatcher = Assert.Single(sources, x => x.Contains("Demo_ChatHub_HubDispatcher"));
        Assert.Contains("GetRequiredService<global::Demo.IStore>(services)", dispatcher);
        Assert.Contains("(int)(5)", dispatcher);
        Assert.Contains("known.IsService(typeof(global::Demo.IStore))", dispatcher);
        Assert.Contains("return new global::Demo.ChatHub();", dispatcher);
    }


    [Fact]
    public void MissingHubMethod()
    {
        var (diagnostics, _) = Run(Usings + """
            [UniversalHubContract] public interface IChat { Task<int> Send(string text); }
            public class ChatHub : UniversalHub<IChat> { public Task<int> Send(int wrong) => Task.FromResult(1); }
            """);
        Assert.Contains(diagnostics, x => x.Id == "SUH001");
    }


    [Fact]
    public void UnsupportedReturnType()
    {
        var (diagnostics, _) = Run(Usings + "[UniversalHubContract] public interface IChat { int Send(string text); }");
        Assert.Contains(diagnostics, x => x.Id == "SUH002");
    }


    [Fact]
    public void OverloadsAreRejected()
    {
        var (diagnostics, _) = Run(Usings + "[UniversalHubContract] public interface IChat { Task Send(string text); Task Send(int n); }");
        Assert.Contains(diagnostics, x => x.Id == "SUH003");
    }


    [Fact]
    public void EventsMustBeActions()
    {
        var (diagnostics, _) = Run(Usings + "[UniversalHubContract] public interface IChat { event EventHandler Said; }");
        Assert.Contains(diagnostics, x => x.Id == "SUH004");
    }


    [Fact]
    public void ContractMustBeMarked()
    {
        var (diagnostics, _) = Run(Usings + """
            public interface IChat { Task Send(string text); }
            public class ChatHub : UniversalHub<IChat> { public Task Send(string text) => Task.CompletedTask; }
            """);
        Assert.Contains(diagnostics, x => x.Id == "SUH005");
    }


    [Fact]
    public void RefParametersAreRejected()
    {
        var (diagnostics, _) = Run(Usings + "[UniversalHubContract] public interface IChat { Task Send(ref int n); }");
        Assert.Contains(diagnostics, x => x.Id == "SUH006");
    }


    [Fact]
    public void ClientCallsGenerateHandlersAndTypedCalls()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            [UniversalHubContract] public interface IGame
            {
                Task Move(int cell);
                event Action<int> Moved;
                Func<string, Task<bool>> Confirm { get; set; }
                Func<int, CancellationToken, Task> Countdown { get; set; }
            }
            public class GameHub : UniversalHub<IGame>
            {
                public async Task Move(int cell)
                {
                    bool ok = await this.Clients.Caller.Confirm("sure?");
                    await this.Clients.Caller.Countdown(3);
                }
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains(sources, x => x.Contains("class GameClient") && x.Contains("OnClientCall") && x.Contains("public global::System.Func<string, global::System.Threading.Tasks.Task<bool>> Confirm { get; set; }"));
        Assert.Contains(sources, x => x.Contains("class GamePushExtensions") && x.Contains("Task<bool> Confirm(") && x.Contains("push.Call<bool>"));
    }


    [Theory]
    [InlineData("Func<string, int> Bad { get; set; }")]                         // not a Task
    [InlineData("Func<string, Task<bool>> Bad { get; }")]                       // no setter
    [InlineData("Func<string, Task<bool>> Bad { get; init; }")]                 // init only
    [InlineData("Func<CancellationToken, int, Task> Bad { get; set; }")]        // the token isn't last
    [InlineData("Func<string, Task> Move { get; set; }")]                      // the name is taken by a method
    public void UnsupportedClientCalls(string member)
    {
        var (diagnostics, _) = Run(Usings + "[UniversalHubContract] public interface IGame { Task Move(int cell); " + member + " }");
        Assert.Contains(diagnostics, x => x.Id is "SUH010" or "SUH009");
    }


    [Fact]
    public void AnExportedContractCompilesOnItsOwnAndGetsAProxy()
    {
        var (diagnostics, sources) = Run(Usings + """
            using System.Text.Json;
            using System.Text.Json.Serialization;
            namespace Demo.Server;
            public enum Team { Red, [JsonStringEnumMemberName("blue")] Blue }
            public record Score(string Player, int Points, Team Team);
            public sealed class Board { public List<Score> Scores { get; set; } = new(); [JsonPropertyName("t")] public DateTimeOffset Taken { get; init; } }
            [UniversalHubContract(ProxyName = "GameProxy"), ExportHubContract(Namespace = "Demo.Contracts")]
            public interface IGame
            {
                Task<Board> GetBoard(Team? team = null);
                IAsyncEnumerable<Score> Live(CancellationToken cancellationToken);
                event Action<Score> Scored;
                Func<Score, Task<bool>> Confirm { get; set; }
            }
            [JsonSerializable(typeof(Board))]
            [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
            public partial class ServerJson : JsonSerializerContext;
            """);

        Assert.DoesNotContain(diagnostics, IsRealError);
        var export = Assert.Single(sources, x => x.Contains("#if SHINY_UNIVERSALHUBS_CONTRACT_EXPORT"));
        Assert.Contains("namespace Demo.Contracts", export);
        Assert.Contains("[global::Shiny.UniversalHubs.UniversalHubContract(ProxyName = \"GameProxy\")]", export);
        Assert.Contains("JsonSourceGenerationOptions", export);
        Assert.Contains("public partial class GameContractJsonContext", export);

        // what the build target writes out: the file without its guard, compiled by a client that has nothing else
        var client = export.Replace("#if SHINY_UNIVERSALHUBS_CONTRACT_EXPORT", "").Replace("#endif // SHINY_UNIVERSALHUBS_CONTRACT_EXPORT", "");
        var (clientDiagnostics, clientSources) = Run(client);
        Assert.DoesNotContain(clientDiagnostics, IsRealError);
        Assert.Contains(clientSources, x => x.Contains("class GameProxy") && x.Contains("Confirm { get; set; }"));
    }


    // these compilations don't run System.Text.Json's own generator, so a JsonSerializerContext is left abstract
    static bool IsRealError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Id is not ("CS0534" or "CS7036");


    [Fact]
    public void ATypeThatCantBeExportedIsReported()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            public record Wrapper<T>(T Value);
            [UniversalHubContract, ExportHubContract] public interface IGame { Task<Wrapper<int>> Get(); }
            """);

        Assert.Contains(diagnostics, x => x.Id == "SUH011" && x.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(sources, x => x.Contains("#if SHINY_UNIVERSALHUBS_CONTRACT_EXPORT"));
    }


    [Fact]
    public void OneWayCallsAndLatestOnlyEventsCompileClean()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            [UniversalHubContract]
            public interface IArena
            {
                [HubDelivery(HubDelivery.Latest)] void Steer(float x, float y);
                [HubDelivery(HubDelivery.Unreliable, Key = 1)] void Look(float angle, int player);
                void Fire(int tick);
                [HubDelivery(HubDelivery.Reliable)] void Say(string text);
                event Action<int> Scored;
                [HubDelivery(HubDelivery.Latest, Key = 0)] event Action<Guid, float> Moved;
            }
            public class ArenaHub : UniversalHub<IArena>
            {
                public void Steer(float x, float y) { }
                public void Look(float angle, int player) { }
                public async Task Fire(int tick, CancellationToken ct) => await Task.Delay(tick, ct);
                public void Say(string text) { }
            }
            """);

        Assert.Empty(diagnostics);
        var proxy = Assert.Single(sources, x => x.Contains("class ArenaClient"));
        Assert.Contains("HubMessageDelivery(global::Shiny.UniversalHubs.HubDelivery.Latest))", proxy);
        Assert.Contains("HubMessageDelivery(global::Shiny.UniversalHubs.HubDelivery.Unreliable, player))", proxy);
        Assert.Contains("this.SendCore(\"Fire\", this.CreateArguments().Write<int>(tick));", proxy);
        var dispatcher = Assert.Single(sources, x => x.Contains("Demo_ArenaHub_HubDispatcher"));
        Assert.Contains("await hub.Fire(a0, cancellationToken)", dispatcher);
        Assert.Contains("{ \"Steer\", \"Look\", \"Fire\", \"Say\", \"Scored\", \"Moved\" }", dispatcher);
    }


    [Theory]
    [InlineData("[HubDelivery(HubDelivery.Latest)] Task Steer(float x);", "SUH012")]
    [InlineData("[HubDelivery(HubDelivery.Latest)] IAsyncEnumerable<int> Steer(float x);", "SUH012")]
    [InlineData("[HubDelivery(HubDelivery.Latest, Key = 1)] void Steer(int player);", "SUH012")]
    [InlineData("[HubDelivery(HubDelivery.Latest, Key = -1)] void Steer(int player);", "SUH012")]
    [InlineData("[HubDelivery(HubDelivery.Latest, Key = 0)] void Steer(int[] players);", "SUH012")]
    [InlineData("[HubDelivery(HubDelivery.Latest, Key = 0)] event Action Steer;", "SUH012")]
    [InlineData("[HubDelivery(HubDelivery.Reliable, Key = 0)] void Steer(int player);", "SUH012")]
    [InlineData("void Steer(int player, CancellationToken ct);", "SUH006")]
    public void DeliveryThatMakesNoSenseIsReported(string member, string id)
    {
        var (diagnostics, _) = Run(Usings + $"namespace Demo; [UniversalHubContract] public interface IArena {{ {member} }}");
        Assert.Contains(diagnostics, x => x.Id == id);
    }


    [Fact]
    public void FilesMediaAndStreamsCompileClean()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            [UniversalHubContract]
            public interface IAlbum
            {
                Task<string> Upload(HubFile photo, string album, CancellationToken ct);
                Task<HubFile?> Find(string name);
                Task<HubFile> Convert(HubFile? photo);
                Task<HubMedia> JoinCall(string call);
                Task Publish(HubMedia media);
                Task<int> Track(IAsyncEnumerable<int> points);
                IAsyncEnumerable<string> Transcribe(IAsyncEnumerable<byte[]> audio, CancellationToken ct);
                Func<string, Task<HubFile>> Fetch { get; set; }
                Func<HubFile, Task> Store { get; set; }
            }
            public class AlbumHub : UniversalHub<IAlbum>
            {
                public Task<string> Upload(HubFile photo, string album) => Task.FromResult(album);
                public Task<HubFile?> Find(string name) => Task.FromResult<HubFile?>(null);
                public Task<HubFile> Convert(HubFile? photo) => Task.FromResult(photo!);
                public Task<HubMedia> JoinCall(string call) => Task.FromResult(new HubMedia());
                public Task Publish(HubMedia media) => Task.CompletedTask;
                public Task<int> Track(IAsyncEnumerable<int> points) => Task.FromResult(0);
                public async IAsyncEnumerable<string> Transcribe(IAsyncEnumerable<byte[]> audio, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
                {
                    await foreach (var x in audio)
                        yield return "x";
                }
            }
            """);

        Assert.Empty(diagnostics);
        var proxy = Assert.Single(sources, x => x.Contains("class AlbumClient"));
        Assert.Contains(".WriteFile(photo)", proxy);
        Assert.Contains(".WriteStream<int>(points)", proxy);
        var dispatcher = Assert.Single(sources, x => x.Contains("Demo_AlbumHub_HubDispatcher"));
        Assert.Contains("args.ReadStream<int>()", dispatcher);
        Assert.Contains("args.SendMedia(", dispatcher);
    }


    [Theory]
    [InlineData("Task Send(HubFile a, HubFile b);")]
    [InlineData("Task Send(HubFile[] files);")]
    [InlineData("Task Send(Post post);")]
    [InlineData("Task<Post> Get();")]
    [InlineData("Task<System.Collections.Generic.List<HubMedia>> Get();")]
    [InlineData("Task Send(IAsyncEnumerable<int> a, IAsyncEnumerable<int> b);")]
    [InlineData("Task<IAsyncEnumerable<int>> Get();")]
    [InlineData("IAsyncEnumerable<HubFile> All();")]
    [InlineData("void Send(HubFile file);")]
    [InlineData("event Action<HubFile> Sent;")]
    [InlineData("event Action<IAsyncEnumerable<int>> Sent;")]
    [InlineData("event Action<HubMedia> Sent;")]
    [InlineData("Func<HubFile, HubFile, Task> Two { get; set; }")]
    public void ALaneThatCantWorkIsReported(string member)
    {
        var (diagnostics, _) = Run(Usings + $"namespace Demo; public record Post(string Text, HubFile Photo); [UniversalHubContract] public interface IAlbum {{ {member} }}");
        Assert.Contains(diagnostics, x => x.Id == "SUH013");
    }


    [Fact]
    public void AnExportedContractKeepsFilesAndStreams()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            public record Point(int X);
            [UniversalHubContract, ExportHubContract]
            public interface IAlbum
            {
                Task<HubFile> Convert(HubFile photo);
                Task Track(IAsyncEnumerable<Point> points);
                Task<HubMedia> Join();
            }
            """);

        Assert.DoesNotContain(diagnostics, x => IsRealError(x) || x.Id == "SUH011");
        var export = Assert.Single(sources, x => x.Contains("#if SHINY_UNIVERSALHUBS_CONTRACT_EXPORT"));
        Assert.Contains("global::Shiny.UniversalHubs.HubFile> Convert(global::Shiny.UniversalHubs.HubFile", export);
        Assert.Contains("record Point", export);
        Assert.DoesNotContain("JsonSerializable(typeof(global::Shiny.UniversalHubs.HubFile", export);
    }


    [Fact]
    public void AnExportedContractKeepsItsDelivery()
    {
        var (diagnostics, sources) = Run(Usings + """
            namespace Demo;
            [UniversalHubContract, ExportHubContract]
            public interface IArena
            {
                [HubDelivery(HubDelivery.Latest, Key = 0)] void Steer(int player, float x);
                [HubDelivery(HubDelivery.Latest)] event Action<int> World;
            }
            """);

        Assert.DoesNotContain(diagnostics, IsRealError);
        var export = Assert.Single(sources, x => x.Contains("#if SHINY_UNIVERSALHUBS_CONTRACT_EXPORT"));
        Assert.Contains("HubDelivery.Latest, Key = 0)] void Steer(", export);
        Assert.Contains("HubDelivery.Latest)] event ", export);
        var (clientDiagnostics, _) = Run(export.Replace("#if SHINY_UNIVERSALHUBS_CONTRACT_EXPORT", "").Replace("#endif // SHINY_UNIVERSALHUBS_CONTRACT_EXPORT", ""));
        Assert.DoesNotContain(clientDiagnostics, IsRealError);
    }
}

using GoToResX.Core;

namespace GoToResX.UnitTests;

public sealed class ResxLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "GoToResX.Tests", Guid.NewGuid().ToString("N"));

    public ResxLocatorTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relativePath, string text = "")
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private const string IndexRazor = """
        @page "/"
        @inject IStringLocalizer<Index> Localizer

        <h1>@Localizer["Title"]</h1>
        """;

    private const string ProgramWithResourcesPath = """
        builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        """;

    private ResxLocation? Locate(string razorPath, string? caretLine = null) =>
        ResxLocator.Locate(razorPath, File.ReadAllText(razorPath), caretLine);

    /// <summary>A resx with a resource class beside it, as Visual Studio's resx code generator makes them. Returns the resx path.</summary>
    private string ResourceClass(string folder, string ns, string name)
    {
        Write($"{folder}/{name}.Designer.cs", $$"""
            namespace {{ns}} {
                [global::System.CodeDom.Compiler.GeneratedCodeAttribute("System.Resources.Tools.StronglyTypedResourceBuilder", "17.0.0.0")]
                internal class {{name}} {
                    internal static string Hello => "";
                }
            }
            """);
        return Write($"{folder}/{name}.resx");
    }

    private void WebProject()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
    }

    [Fact]
    public void OpensTheResxBesideAResourceClassUsedDirectly()
    {
        WebProject();
        var resx = ResourceClass("Project.Web/Strings", "Project.Web.Strings", "SharedStrings");
        var razor = Write("Project.Web/Pages/Index.razor", "<h1>@SharedStrings.Hello</h1>");

        Assert.Equal(resx, Locate(razor, "<h1>@SharedStrings.Hello</h1>")!.ResxPath);
    }

    [Fact]
    public void OpensTheResxForAFullyQualifiedResourceClass()
    {
        WebProject();
        ResourceClass("Project.Web/Strings", "Project.Web.Strings", "SharedStrings");
        var other = ResourceClass("Project.Web/Other", "Project.Web.Other", "SharedStrings");
        const string line = "<h1>@Project.Web.Other.SharedStrings.Hello</h1>";
        var razor = Write("Project.Web/Pages/Index.razor", line);

        Assert.Equal(other, Locate(razor, line)!.ResxPath);
    }

    [Fact]
    public void DoesNotGuessBetweenResourceClassesWithTheSameName()
    {
        WebProject();
        ResourceClass("Project.Web/Strings", "Project.Web.Strings", "SharedStrings");
        ResourceClass("Project.Web/Other", "Project.Web.Other", "SharedStrings");
        const string line = "<h1>@SharedStrings.Hello</h1>";
        var razor = Write("Project.Web/Pages/Index.razor", line);

        var result = Locate(razor, line)!;

        Assert.Null(result.ResxPath);
        Assert.Contains("Project.Web.Strings.SharedStrings", result.Reason);
        Assert.Contains("Project.Web.Other.SharedStrings", result.Reason);
    }

    [Fact]
    public void IgnoresFormDesignersBesideAResx()
    {
        WebProject();
        Write("Project.Web/Forms/MainForm.Designer.cs", "namespace Project.Web.Forms { partial class MainForm { } }");
        Write("Project.Web/Forms/MainForm.resx");
        const string line = "<h1>@MainForm.Title</h1>";
        var razor = Write("Project.Web/Pages/Index.razor", line);

        Assert.Null(Locate(razor, line)!.ResxPath);
    }

    [Theory]
    [InlineData(5, "Index.resx")]          // inside @Localizer["Title"]
    [InlineData(25, "SharedStrings.resx")] // inside @SharedStrings.Hello
    public void PicksTheLocalizerOrResourceClassUnderTheCaret(int column, string expectedFile)
    {
        WebProject();
        ResourceClass("Project.Web/Strings", "Project.Web.Strings", "SharedStrings");
        Write("Project.Web/Resources/Pages/Index.resx");
        const string line = "<p>@Localizer[\"Title\"] @SharedStrings.Hello</p>";
        var razor = Write("Project.Web/Pages/Index.razor", "@inject IStringLocalizer<Index> Localizer\n" + line);

        Assert.Equal(expectedFile, Path.GetFileName(ResxLocator.Locate(razor, File.ReadAllText(razor), line, column)!.ResxPath));
    }

    [Fact]
    public void PrefersTheComponentsLocalizerOverResourceClassesWhenTheCaretIsElsewhere()
    {
        WebProject();
        ResourceClass("Project.Web/Strings", "Project.Web.Strings", "SharedStrings");
        var own = Write("Project.Web/Resources/Pages/Index.resx");
        var razor = Write("Project.Web/Pages/Index.razor", "@inject IStringLocalizer<Index> Localizer\n<p>@SharedStrings.Hello</p>\n<div>");

        Assert.Equal(own, Locate(razor, "<div>")!.ResxPath);
    }

    [Fact]
    public void UsesTheFirstResourceClassInTheFileWhenThereAreNoLocalizers()
    {
        WebProject();
        var first = ResourceClass("Project.Web/Strings", "Project.Web.Strings", "SharedStrings");
        ResourceClass("Project.Web/Strings", "Project.Web.Strings", "PageStrings");
        var razor = Write("Project.Web/Pages/Index.razor", "<h1>@SharedStrings.Hello</h1>\n<p>@PageStrings.Hello</p>\n<div>");

        Assert.Equal(first, Locate(razor, "<div>")!.ResxPath);
    }

    [Fact]
    public void FindsResxUnderResourcesPathMirroringTheNamespace()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Index.razor", IndexRazor);
        var resx = Write("Project.Web/Resources/Pages/Index.resx");
        Write("Project.Web/Resources/Pages/Index.fr.resx");

        var result = Locate(razor);

        Assert.Equal("Project.Web.Pages.Index", result!.LocalizerType);
        Assert.Equal("Project.Web.Resources.Pages.Index", result.ExpectedResourceName);
        Assert.Equal(resx, result.ResxPath);
    }

    [Fact]
    public void FindsDottedResxFileName()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Index.razor", IndexRazor);
        var resx = Write("Project.Web/Resources/Pages.Index.resx");

        Assert.Equal(resx, Locate(razor)!.ResxPath);
    }

    [Fact]
    public void FindsResxNextToComponentWithoutResourcesPath()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", "builder.Services.AddLocalization();");
        var razor = Write("Project.Web/Pages/Index.razor", IndexRazor);
        var resx = Write("Project.Web/Pages/Index.resx");

        Assert.Equal(resx, Locate(razor)!.ResxPath);
    }

    [Fact]
    public void MatchesFileNameCaseInsensitively()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Index.razor", IndexRazor);
        var resx = Write("Project.Web/Resources/Pages/index.resx");

        Assert.Equal(resx, Locate(razor)!.ResxPath);
    }

    [Fact]
    public void FallsBackToTheOnlyResxWithTheSameNameWhenItIsInTheWrongPlace()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Admin/Index.razor", IndexRazor);
        var misplaced = Write("Project.Web/Resources/Index.resx");
        Write("Project.Web/Resources/Index.fr.resx");

        var result = Locate(razor);

        Assert.Equal("Project.Web.Resources.Pages.Admin.Index", result!.ExpectedResourceName);
        Assert.Equal(misplaced, result.ResxPath);
    }

    [Fact]
    public void DoesNotGuessBetweenSeveralResxWithTheSameName()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Admin/Index.razor", IndexRazor);
        Write("Project.Web/Resources/Index.resx");
        Write("Project.Web/Resources/Pages/Index.resx");

        Assert.Null(Locate(razor)!.ResxPath);
    }

    [Fact]
    public void DoesNotFallBackToAnotherComponentsResx()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        Write("Project.Web/Pages/Index.razor", IndexRazor);
        Write("Project.Web/Resources/Pages/Index.resx");
        var razor = Write("Project.Web/Pages/Admin/Index.razor", IndexRazor);

        Assert.Null(Locate(razor)!.ResxPath);
    }

    [Fact]
    public void OpensCultureFileWhenThereIsNoNeutralOne()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Index.razor", IndexRazor);
        var en = Write("Project.Web/Resources/Pages/Index.en.resx");
        Write("Project.Web/Resources/Pages/Index.fr.resx");

        Assert.Equal(en, Locate(razor)!.ResxPath);
    }

    [Fact]
    public void FindsResourcesPathOutsideProgramCs()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", "builder.Services.AddAppServices();");
        Write("Project.Web/Setup/ServiceSetup.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Admin/Index.razor", IndexRazor);
        Write("Project.Web/Resources/Pages/Index.resx");
        var admin = Write("Project.Web/Resources/Pages/Admin/Index.resx");

        Assert.Equal(admin, Locate(razor)!.ResxPath);
    }

    [Fact]
    public void UsesRootNamespaceFromDirectoryBuildProps()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><RootNamespace>Contoso.Web</RootNamespace></PropertyGroup></Project>");
        Write("src/Web/Web.csproj", "<Project />");
        Write("src/Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("src/Web/Pages/Index.razor", IndexRazor);

        Assert.Equal("Contoso.Web.Pages.Index", Locate(razor)!.LocalizerType);
    }

    [Fact]
    public void ProjectRootNamespaceOverridesDirectoryBuildProps()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><RootNamespace>Contoso.Shared</RootNamespace></PropertyGroup></Project>");
        Write("src/Web/Web.csproj", "<Project><PropertyGroup><RootNamespace>Contoso.Web</RootNamespace></PropertyGroup></Project>");
        Write("src/Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("src/Web/Pages/Index.razor", IndexRazor);

        Assert.Equal("Contoso.Web.Pages.Index", Locate(razor)!.LocalizerType);
    }

    [Fact]
    public void UsesRootNamespaceFromProjectFile()
    {
        Write("src/Web/Web.csproj", "<Project><PropertyGroup><RootNamespace>Contoso.Web</RootNamespace></PropertyGroup></Project>");
        Write("src/Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("src/Web/Pages/Index.razor", IndexRazor);
        var resx = Write("src/Web/Resources/Pages/Index.resx");

        var result = Locate(razor);

        Assert.Equal("Contoso.Web.Pages.Index", result!.LocalizerType);
        Assert.Equal(resx, result.ResxPath);
    }

    [Fact]
    public void UsesNamespaceDirectiveFromImports()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        Write("Project.Web/_Imports.razor", "@namespace Other.Name");
        var razor = Write("Project.Web/Pages/Index.razor", IndexRazor);

        Assert.Equal("Other.Name.Pages.Index", Locate(razor)!.LocalizerType);
    }

    [Fact]
    public void FindsLocalizerInjectedInCodeBehind()
    {
        Write("Project.Web/Project.Web.csproj", "<Project />");
        Write("Project.Web/Program.cs", ProgramWithResourcesPath);
        var razor = Write("Project.Web/Pages/Index.razor", "<h1>@L[\"Title\"]</h1>");
        Write("Project.Web/Pages/Index.razor.cs", """
            namespace Project.Web.Pages;
            public partial class Index
            {
                [Inject] private IStringLocalizer<Shared> L { get; set; } = default!;
            }
            """);
        Write("Project.Web/Shared.cs", "namespace Project.Web;\npublic class Shared { }");
        var resx = Write("Project.Web/Resources/Shared.resx");

        var result = Locate(razor, "<h1>@L[\"Title\"]</h1>");

        Assert.Equal("Project.Web.Shared", result!.LocalizerType);
        Assert.Equal(resx, result.ResxPath);
    }

    [Fact]
    public void PicksTheLocalizerUsedOnTheCaretLine()
    {
        var localizers = new List<(string, string)> { ("Index", "Localizer"), ("SharedResource", "SharedLoc") };

        Assert.Equal("SharedResource", ResxLocator.ChooseLocalizer(localizers, "<p>@SharedLoc[\"Save\"]</p>", null, "Index")!.Value.TypeName);
        Assert.Equal("Index", ResxLocator.ChooseLocalizer(localizers, "<p>@Localizer[\"Save\"]</p>", null, "Index")!.Value.TypeName);
    }

    [Theory]
    [InlineData(8, "Index")]            // inside @Localizer["A"]
    [InlineData(25, "SharedResource")]  // inside @SharedLoc["B"]
    [InlineData(0, "Index")]            // before both: the nearest
    [InlineData(19, "Index")]           // between them, nearer the first
    [InlineData(40, "SharedResource")]  // after both: the nearest
    [InlineData(null, "Index")]         // no caret column: the leftmost
    public void PicksTheLocalizerUnderTheCaretWhenALineUsesSeveral(int? column, string expected)
    {
        var localizers = new List<(string, string)> { ("SharedResource", "SharedLoc"), ("Index", "Localizer") };
        const string line = "<p>@Localizer[\"A\"] | @SharedLoc[\"B\"]</p>";

        Assert.Equal(expected, ResxLocator.ChooseLocalizer(localizers, line, column, "Index")!.Value.TypeName);
    }

    [Fact]
    public void PrefersTheComponentsOwnLocalizerWhenTheCaretIsElsewhere()
    {
        var localizers = new List<(string, string)> { ("SharedResource", "SharedLoc"), ("Index", "Localizer") };

        Assert.Equal("Index", ResxLocator.ChooseLocalizer(localizers, "<div>", 2, "Index")!.Value.TypeName);
    }

    [Theory]
    [InlineData("@inject IStringLocalizer<Index> Localizer", "Index", "Localizer")]
    [InlineData("@inject Microsoft.Extensions.Localization.IStringLocalizer<Project.Web.Pages.Index> L", "Project.Web.Pages.Index", "L")]
    [InlineData("@inject IHtmlLocalizer<Index> Html", "Index", "Html")]
    [InlineData("[Inject] public IStringLocalizer<Index>? Loc { get; set; }", "Index", "Loc")]
    public void ParsesLocalizerDeclarations(string text, string type, string name) =>
        Assert.Equal((type, name), ResxLocator.FindLocalizers(text).Single());

    [Theory]
    [InlineData("Index.resx", true)]
    [InlineData("Index.fr.resx", false)]
    [InlineData("Index.en-GB.resx", false)]
    [InlineData("Pages.Index.resx", true)]
    public void DetectsCultureFiles(string file, bool neutral) =>
        Assert.Equal(neutral, ResxLocator.IsNeutral(file));
}

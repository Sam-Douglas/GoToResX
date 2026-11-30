using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace GoToResX.Core;

/// <summary>The outcome of ResxLocator.Locate.</summary>
/// <param name="ResxPath">The .resx file to open (the neutral one if there is one), or null if none was found.</param>
/// <param name="LocalizerType">The full name of the localizer's T or of the resource class, as far as it could be resolved.</param>
/// <param name="ExpectedResourceName">The resource name the runtime looks for, e.g. Project.Web.Resources.Pages.Index.</param>
/// <param name="Reason">Why no file was found, when it's something other than no resx matching.</param>
public sealed class ResxLocation(string? resxPath, string localizerType, string expectedResourceName, string? reason = null)
{
    public string? ResxPath { get; } = resxPath;
    public string LocalizerType { get; } = localizerType;
    public string ExpectedResourceName { get; } = expectedResourceName;
    public string? Reason { get; } = reason;
}

/// <summary>
/// Finds the .resx file that a Razor component's string localizer reads from.
/// </summary>
/// <remarks>
/// Follows the runtime's rules (ResourceManagerStringLocalizerFactory): the resource name is the project's root
/// namespace, then ResourcesPath, then T's full name with the root namespace removed. MSBuild names each
/// embedded .resx after the root namespace plus its folder path, so the two can be matched directly.
/// </remarks>
public static class ResxLocator
{
    private static readonly Regex LocalizerDeclaration = new(
        @"\bI(?:String|Html)Localizer\s*<\s*(?:global::)?(?<type>[\w.]+)\s*>\??\s+@?(?<name>\w+)",
        RegexOptions.Compiled);

    private static readonly Regex RazorNamespaceDirective = new(@"^\s*@namespace\s+(?<ns>[\w.]+)", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex CSharpNamespace = new(@"^\s*namespace\s+(?<ns>[\w.]+)", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ResourcesPathSetting = new(@"\bResourcesPath\s*=\s*""(?<path>[^""]*)""", RegexOptions.Compiled);
    private static readonly Regex RootNamespaceProperty = new(@"<RootNamespace>\s*(?<ns>[^<]+?)\s*</RootNamespace>", RegexOptions.Compiled);
    private static readonly Regex AssemblyNameProperty = new(@"<AssemblyName>\s*(?<ns>[^<]+?)\s*</AssemblyName>", RegexOptions.Compiled);

    private static readonly Regex CultureSuffix = new(@"^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$", RegexOptions.Compiled);

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".vs", ".git"];

    /// <summary>
    /// Finds the .resx file for the localizer or resource class used in a Razor component.
    /// </summary>
    /// <param name="razorFilePath">Full path of the .razor file.</param>
    /// <param name="razorText">The file's current text (may have unsaved edits).</param>
    /// <param name="caretLineText">The line the caret is on, used to pick a localizer or resource class when the component uses several.</param>
    /// <param name="caretColumn">The caret's position within that line, used when the line uses several.</param>
    /// <returns>Null if the file isn't inside a project.</returns>
    public static ResxLocation? Locate(string razorFilePath, string razorText, string? caretLineText, int? caretColumn = null)
    {
        var projectFile = FindProjectFile(razorFilePath);
        if (projectFile is null)
            return null;

        var projectDir = Path.GetDirectoryName(projectFile)!;
        var rootNamespace = GetRootNamespace(projectFile);
        var files = EnumerateProjectFiles(projectDir).ToList();

        var componentName = ComponentName(razorFilePath);
        var codeBehindPath = razorFilePath + ".cs";
        var codeBehindText = File.Exists(codeBehindPath) ? File.ReadAllText(codeBehindPath) : null;

        var localizers = FindLocalizers(razorText)
            .Concat(codeBehindText is null ? [] : FindLocalizers(codeBehindText))
            .Concat(ImportsFiles(razorFilePath, projectDir).SelectMany(path => FindLocalizers(File.ReadAllText(path))))
            .ToList();
        var resourceClasses = FindResourceClasses(files).ToList();

        List<Usage> lineUsages = string.IsNullOrEmpty(caretLineText)
            ? []
            : LocalizerUsages(caretLineText!, localizers).Concat(ResourceClassUsages(caretLineText!, resourceClasses)).ToList();
        var picked = PickByCaret(lineUsages, caretColumn);

        if (picked?.Classes is { } pickedClasses)
            return ForResourceClass(pickedClasses);

        var localizer = picked?.Localizer ?? DefaultLocalizer(localizers, componentName);
        if (localizer is null)
        {
            // No localizers at all: the component may use resource classes directly.
            var firstClassUsage = FirstUsage(ResourceClassUsages(razorText, resourceClasses))
                ?? (codeBehindText is null ? null : FirstUsage(ResourceClassUsages(codeBehindText, resourceClasses)));
            if (firstClassUsage is not null)
                return ForResourceClass(firstClassUsage.Classes!);
        }

        // Nothing to go on: assume the component would use IStringLocalizer<ThisComponent>.
        var typeName = localizer?.TypeName ?? componentName;
        var fullTypeName = ResolveTypeName(typeName, componentName, razorFilePath, razorText, codeBehindText, projectDir, rootNamespace, files);

        var resourcesPath = FindResourcesPath(files);
        var expected = ExpectedResourceName(fullTypeName, rootNamespace, resourcesPath);

        // Neutral files first, then culture files, for projects that only have e.g. Index.en.resx and Index.fr.resx.
        var resxFiles = files
            .Where(f => f.EndsWith(".resx", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => IsNeutral(f) ? 0 : 1)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string Manifest(string resx) => ManifestName(WithoutCulture(resx), projectDir, rootNamespace);

        var match = resxFiles.FirstOrDefault(f => string.Equals(Manifest(f), expected, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            // Don't fall back to a resx that belongs to another component with the same name, e.g. Pages/Index.resx for Pages/Admin/Index.razor.
            var taken = OtherComponentsResourceNames(SimpleName(fullTypeName), fullTypeName, files, projectDir, rootNamespace, resourcesPath);
            match = OnlyResxNamed(resxFiles.Where(f => !taken.Contains(Manifest(f))), SimpleName(fullTypeName));
        }

        return new ResxLocation(match, fullTypeName, expected);
    }

    /// <summary>The resource names expected by other components called simpleName, excluding the type being looked up.</summary>
    private static HashSet<string> OtherComponentsResourceNames(
        string simpleName, string fullTypeName, IEnumerable<string> files, string projectDir, string rootNamespace, string? resourcesPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var razor in files.Where(f => string.Equals(Path.GetFileName(f), simpleName + ".razor", StringComparison.OrdinalIgnoreCase)))
        {
            var behind = razor + ".cs";
            var otherType = ComponentNamespace(razor, File.ReadAllText(razor), File.Exists(behind) ? File.ReadAllText(behind) : null, projectDir, rootNamespace) + "." + simpleName;
            if (!string.Equals(otherType, fullTypeName, StringComparison.OrdinalIgnoreCase))
                names.Add(ExpectedResourceName(otherType, rootNamespace, resourcesPath));
        }

        return names;
    }

    /// <summary>Index.fr.resx becomes Index.resx; neutral files are unchanged.</summary>
    private static string WithoutCulture(string resxPath)
    {
        if (IsNeutral(resxPath))
            return resxPath;

        var name = Path.GetFileNameWithoutExtension(resxPath);
        return Path.Combine(Path.GetDirectoryName(resxPath)!, name.Substring(0, name.LastIndexOf('.')) + ".resx");
    }

    /// <summary>Every IStringLocalizer or IHtmlLocalizer declared in the text, as its type argument and variable name.</summary>
    public static IEnumerable<(string TypeName, string VariableName)> FindLocalizers(string text) =>
        LocalizerDeclaration.Matches(text).Cast<Match>().Select(m => (m.Groups["type"].Value, m.Groups["name"].Value));

    /// <summary>
    /// The localizer used on the caret's line (the usage the caret is in, else the nearest one, else the leftmost when
    /// there's no caret column); otherwise the one whose type argument is the component itself; otherwise the first one declared.
    /// </summary>
    public static (string TypeName, string VariableName)? ChooseLocalizer(
        IReadOnlyList<(string TypeName, string VariableName)> localizers, string? caretLineText, int? caretColumn, string componentName)
    {
        var picked = string.IsNullOrEmpty(caretLineText) ? null : PickByCaret(LocalizerUsages(caretLineText!, localizers).ToList(), caretColumn);
        return picked?.Localizer ?? DefaultLocalizer(localizers, componentName);
    }

    /// <summary>The one whose type argument is the component itself, else the first one declared.</summary>
    private static (string TypeName, string VariableName)? DefaultLocalizer(
        IReadOnlyList<(string TypeName, string VariableName)> localizers, string componentName)
    {
        foreach (var localizer in localizers)
        {
            if (SimpleName(localizer.TypeName) == componentName)
                return localizer;
        }

        return localizers.Count > 0 ? localizers[0] : null;
    }

    /// <summary>A localizer or resource class used in some text, and where.</summary>
    private sealed class Usage(int start, int end, (string TypeName, string VariableName)? localizer, IReadOnlyList<ResourceClass>? classes)
    {
        public int Start { get; } = start;
        public int End { get; } = end;
        public (string TypeName, string VariableName)? Localizer { get; } = localizer;

        /// <summary>The resource classes the usage could mean: one, unless an unqualified name matches several.</summary>
        public IReadOnlyList<ResourceClass>? Classes { get; } = classes;
    }

    /// <summary>A class generated from a .resx by Visual Studio's resx code generator, e.g. SharedStrings in SharedStrings.Designer.cs.</summary>
    private sealed class ResourceClass(string name, string ns, string resxPath)
    {
        public string Name { get; } = name;
        public string Namespace { get; } = ns;
        public string ResxPath { get; } = resxPath;
        public string FullName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
    }

    /// <summary>The usage the caret is in, else the nearest one, else the leftmost when there's no caret column.</summary>
    private static Usage? PickByCaret(IReadOnlyList<Usage> usages, int? caretColumn)
    {
        var ordered = usages.OrderBy(u => u.Start);
        if (caretColumn is not { } column)
            return ordered.FirstOrDefault();

        return ordered
            .OrderBy(u => column < u.Start ? u.Start - column : column > u.End ? column - u.End : 0)
            .FirstOrDefault();
    }

    private static Usage? FirstUsage(IEnumerable<Usage> usages) => usages.OrderBy(u => u.Start).FirstOrDefault();

    /// <summary>Uses of the localizers in the text, e.g. Localizer["Title"].</summary>
    private static IEnumerable<Usage> LocalizerUsages(string text, IEnumerable<(string TypeName, string VariableName)> localizers) =>
        localizers.SelectMany(localizer => Regex.Matches(text, $@"(?<![\w.])@?{Regex.Escape(localizer.VariableName)}\s*\[")
            .Cast<Match>()
            .Select(m => new Usage(m.Index, UsageEnd(text, m.Index + m.Length), localizer, null)));

    /// <summary>
    /// Uses of the resource classes in the text, e.g. SharedStrings.Hello or Project.Strings.SharedStrings.Hello.
    /// A qualified use must match the class's namespace (or the end of it).
    /// </summary>
    private static IEnumerable<Usage> ResourceClassUsages(string text, IReadOnlyList<ResourceClass> classes)
    {
        foreach (var sameName in classes.GroupBy(c => c.Name))
        {
            var pattern = $@"(?<![\w.])(?<qualifier>(?:[A-Za-z_]\w*\.)*){Regex.Escape(sameName.Key)}\.(?<member>[A-Za-z_]\w*)";
            foreach (Match match in Regex.Matches(text, pattern))
            {
                // File names such as SharedStrings.resx or SharedStrings.Designer.cs aren't uses of the class.
                if (match.Groups["member"].Value is "resx" or "Designer")
                    continue;

                var qualifier = match.Groups["qualifier"].Value.TrimEnd('.');
                var candidates = sameName
                    .Where(c => qualifier.Length == 0 || c.Namespace == qualifier || c.Namespace.EndsWith("." + qualifier, StringComparison.Ordinal))
                    .ToList();

                if (candidates.Count > 0)
                    yield return new Usage(match.Index, match.Index + match.Length, null, candidates);
            }
        }
    }

    /// <summary>Every X.Designer.cs with an X.resx beside it that Visual Studio's resx code generator made.</summary>
    private static IEnumerable<ResourceClass> FindResourceClasses(IEnumerable<string> files)
    {
        foreach (var designer in files.Where(f => f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)))
        {
            var fileName = Path.GetFileName(designer);
            var name = fileName.Substring(0, fileName.Length - ".Designer.cs".Length);
            var resx = Path.Combine(Path.GetDirectoryName(designer)!, name + ".resx");
            if (!File.Exists(resx))
                continue;

            // Form designers (WinForms) also sit beside a .resx; only the resx code generator writes this.
            var text = File.ReadAllText(designer);
            if (!text.Contains("StronglyTypedResourceBuilder"))
                continue;

            var ns = CSharpNamespace.Match(text);
            yield return new ResourceClass(name, ns.Success ? ns.Groups["ns"].Value : "", resx);
        }
    }

    /// <summary>The resx beside the resource class, unless an unqualified name could mean several classes.</summary>
    private static ResxLocation ForResourceClass(IReadOnlyList<ResourceClass> classes)
    {
        if (classes.Count == 1)
            return new ResxLocation(classes[0].ResxPath, classes[0].FullName, classes[0].FullName);

        var name = classes[0].Name;
        return new ResxLocation(null, name, name,
            $"{name} could be any of {string.Join(", ", classes.Select(c => c.FullName))}, so it can't tell which resx to open.");
    }

    /// <summary>Where a usage such as Localizer["Title"] ends: just after its closing bracket, or the end of the line.</summary>
    private static int UsageEnd(string line, int afterOpeningBracket)
    {
        var close = line.IndexOf(']', afterOpeningBracket);
        return close < 0 ? line.Length : close + 1;
    }

    /// <summary>The resource name the runtime looks up for fullTypeName.</summary>
    public static string ExpectedResourceName(string fullTypeName, string rootNamespace, string? resourcesPath)
    {
        var relative = fullTypeName.StartsWith(rootNamespace + ".", StringComparison.Ordinal)
            ? fullTypeName.Substring(rootNamespace.Length + 1)
            : fullTypeName;

        var prefix = string.IsNullOrWhiteSpace(resourcesPath)
            ? rootNamespace
            : rootNamespace + "." + resourcesPath!.Trim('/', '\\', '.').Replace('/', '.').Replace('\\', '.');

        return prefix + "." + relative;
    }

    /// <summary>The manifest resource name MSBuild gives a .resx file: root namespace plus its path, with dots.</summary>
    public static string ManifestName(string resxPath, string projectDir, string rootNamespace)
    {
        var relative = MakeRelative(projectDir, resxPath);
        relative = relative.Substring(0, relative.Length - ".resx".Length);
        var dotted = string.Join(".", relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Select(SanitizeIdentifier));
        return rootNamespace + "." + dotted;
    }

    private static string ResolveTypeName(
        string typeName, string componentName, string razorFilePath, string razorText, string? codeBehindText,
        string projectDir, string rootNamespace, IReadOnlyList<string> files)
    {
        // A dotted name is treated as already qualified.
        if (typeName.Contains('.'))
            return typeName;

        if (typeName == componentName)
            return ComponentNamespace(razorFilePath, razorText, codeBehindText, projectDir, rootNamespace) + "." + typeName;

        // Another component or class in the project with that name.
        var razor = files.FirstOrDefault(f => string.Equals(Path.GetFileName(f), typeName + ".razor", StringComparison.OrdinalIgnoreCase));
        if (razor is not null)
        {
            var behind = razor + ".cs";
            return ComponentNamespace(razor, File.ReadAllText(razor), File.Exists(behind) ? File.ReadAllText(behind) : null, projectDir, rootNamespace) + "." + typeName;
        }

        var cs = files.FirstOrDefault(f => string.Equals(Path.GetFileName(f), typeName + ".cs", StringComparison.OrdinalIgnoreCase));
        if (cs is not null)
        {
            var ns = CSharpNamespace.Match(File.ReadAllText(cs));
            if (ns.Success)
                return ns.Groups["ns"].Value + "." + typeName;
        }

        return rootNamespace + "." + typeName;
    }

    /// <summary>
    /// A component's namespace: its own @namespace, else its code-behind's namespace, else the nearest
    /// _Imports.razor @namespace plus the folders below it, else the root namespace plus its folders.
    /// </summary>
    public static string ComponentNamespace(string razorFilePath, string razorText, string? codeBehindText, string projectDir, string rootNamespace)
    {
        var own = RazorNamespaceDirective.Match(razorText);
        if (own.Success)
            return own.Groups["ns"].Value;

        if (codeBehindText is not null)
        {
            var behind = CSharpNamespace.Match(codeBehindText);
            if (behind.Success)
                return behind.Groups["ns"].Value;
        }

        var folder = Path.GetDirectoryName(razorFilePath)!;
        foreach (var imports in ImportsFiles(razorFilePath, projectDir))
        {
            var directive = RazorNamespaceDirective.Match(File.ReadAllText(imports));
            if (directive.Success)
                return Combine(directive.Groups["ns"].Value, NamespaceSuffix(Path.GetDirectoryName(imports)!, folder));
        }

        return Combine(rootNamespace, NamespaceSuffix(projectDir, folder));
    }

    /// <summary>_Imports.razor files from the component's folder up to the project folder, nearest first.</summary>
    private static IEnumerable<string> ImportsFiles(string razorFilePath, string projectDir)
    {
        var root = Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dir = Path.GetDirectoryName(Path.GetFullPath(razorFilePath));

        while (dir is not null && dir.Length >= root.Length)
        {
            var imports = Path.Combine(dir, "_Imports.razor");
            if (File.Exists(imports) && !string.Equals(Path.GetFullPath(imports), Path.GetFullPath(razorFilePath), StringComparison.OrdinalIgnoreCase))
                yield return imports;

            dir = Path.GetDirectoryName(dir);
        }
    }

    private static string? FindProjectFile(string filePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        while (dir is not null)
        {
            var project = SafeEnumerateFiles(dir, "*.csproj").FirstOrDefault();
            if (project is not null)
                return project;

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    /// <summary>
    /// The project's RootNamespace property, else one set in a Directory.Build.props above it, else the project's
    /// AssemblyName property, else the project file's name.
    /// </summary>
    public static string GetRootNamespace(string projectFile)
    {
        var projectText = File.ReadAllText(projectFile);

        var name = PropertyValue(RootNamespaceProperty, projectText)
            ?? DirectoryBuildProps(projectFile).Select(props => PropertyValue(RootNamespaceProperty, File.ReadAllText(props))).FirstOrDefault(value => value is not null)
            ?? PropertyValue(AssemblyNameProperty, projectText)
            ?? Path.GetFileNameWithoutExtension(projectFile);

        return string.Join(".", name.Split('.').Select(SanitizeIdentifier));
    }

    /// <summary>The property's value, or null if it isn't set or uses MSBuild variables.</summary>
    private static string? PropertyValue(Regex property, string text)
    {
        var match = property.Match(text);
        return match.Success && !match.Groups["ns"].Value.Contains("$(") ? match.Groups["ns"].Value : null;
    }

    /// <summary>Directory.Build.props files from the project's folder upwards, nearest first.</summary>
    private static IEnumerable<string> DirectoryBuildProps(string projectFile)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(projectFile));
        while (dir is not null)
        {
            var props = Path.Combine(dir, "Directory.Build.props");
            if (File.Exists(props))
                yield return props;

            dir = Path.GetDirectoryName(dir);
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern).ToList(); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try { return Directory.EnumerateDirectories(dir).ToList(); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> EnumerateProjectFiles(string projectDir)
    {
        var pending = new Stack<string>();
        pending.Push(projectDir);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();

            foreach (var file in SafeEnumerateFiles(dir, "*"))
                yield return file;

            foreach (var sub in SafeEnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;

                // Folder links can point back up the tree, so don't follow them.
                if (IsLink(sub))
                    continue;

                // A nested project's files belong to that project.
                if (SafeEnumerateFiles(sub, "*.csproj").Any())
                    continue;

                pending.Push(sub);
            }
        }
    }

    private static bool IsLink(string dir)
    {
        try { return (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>The ResourcesPath set in AddLocalization(...), read from any .cs file, checking Program.cs and Startup.cs first.</summary>
    private static string? FindResourcesPath(IEnumerable<string> files)
    {
        var sources = files
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f) is "Program.cs" or "Startup.cs" ? 0 : 1);

        foreach (var file in sources)
        {
            var match = ResourcesPathSetting.Match(File.ReadAllText(file));
            if (match.Success)
                return match.Groups["path"].Value;
        }

        return null;
    }

    /// <summary>True for Index.resx, false for culture files such as Index.fr.resx or Index.en-GB.resx.</summary>
    public static bool IsNeutral(string resxPath)
    {
        var name = Path.GetFileNameWithoutExtension(resxPath);
        var dot = name.LastIndexOf('.');
        if (dot < 0)
            return true;

        var suffix = name.Substring(dot + 1);
        if (!CultureSuffix.IsMatch(suffix))
            return true;

        try
        {
            var culture = CultureInfo.GetCultureInfo(suffix);
            // .NET (ICU) accepts any well-formed name as a custom culture; a real one has a display name other than its tag.
            return culture.Equals(CultureInfo.InvariantCulture)
                || (culture.CultureTypes & CultureTypes.UserCustomCulture) != 0
                || string.Equals(culture.EnglishName, suffix, StringComparison.OrdinalIgnoreCase)
                || culture.EnglishName.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase);
        }
        catch (CultureNotFoundException)
        {
            return true;
        }
    }

    /// <summary>
    /// The resx named after the type (e.g. Index.resx or Pages.Index.resx), but only if there's exactly one.
    /// Its culture files count as the same resx. With several to choose from, it would be a guess, so null.
    /// </summary>
    private static string? OnlyResxNamed(IEnumerable<string> resxFiles, string simpleName)
    {
        var candidates = resxFiles
            .Where(f =>
            {
                var name = Path.GetFileNameWithoutExtension(WithoutCulture(f));
                return string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("." + simpleName, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        var distinct = candidates.Select(WithoutCulture).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return distinct == 1 ? candidates[0] : null;
    }

    private static string ComponentName(string razorFilePath) => Path.GetFileNameWithoutExtension(razorFilePath);

    private static string SimpleName(string typeName)
    {
        var dot = typeName.LastIndexOf('.');
        return dot < 0 ? typeName : typeName.Substring(dot + 1);
    }

    private static string NamespaceSuffix(string baseDir, string dir)
    {
        var relative = MakeRelative(baseDir, dir);
        return string.Join(".", relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Select(SanitizeIdentifier));
    }

    private static string Combine(string ns, string suffix) => suffix.Length == 0 ? ns : ns + "." + suffix;

    private static string MakeRelative(string baseDir, string path)
    {
        var root = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : Path.GetFileName(full);
    }

    /// <summary>Folder names become namespace parts the way MSBuild and Razor do it: invalid characters become underscores.</summary>
    private static string SanitizeIdentifier(string part)
    {
        var chars = part.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '.' ? c : '_').ToArray();
        var result = new string(chars);
        return result.Length > 0 && char.IsDigit(result[0]) ? "_" + result : result;
    }
}

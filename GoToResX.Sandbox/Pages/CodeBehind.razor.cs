using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace GoToResX.Sandbox.Pages;

public partial class CodeBehind
{
    [Inject] private IStringLocalizer<CodeBehind> L { get; set; } = default!;
}

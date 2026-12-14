using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.JSInterop;

namespace Recall.Web;

[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Microsoft.AspNetCore.Components.NavigationOptions))]
internal partial class InteropJson : JsonSerializerContext
{
    // JSRuntime handles its reference types, but ordinary JS arguments need
    // metadata too. The .NET 11 host exposes these options as protected internal.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_JsonSerializerOptions")]
    internal static extern JsonSerializerOptions GetOptions(JSRuntime runtime);
}

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Checks
{
    internal const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
        <PropertyGroup><TargetFramework>net11.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
        <ItemGroup>
        <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.8.1" />
        <PackageReference Include="xunit" Version="2.9.3" />
        <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
        </ItemGroup>
        </Project>
        """;
}

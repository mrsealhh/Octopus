namespace Octopus.App.Plugins.Rendering;

/// <summary>
/// Modular contributor of declarative plugin UI components registered into <see cref="UiComponents"/>.
/// Keeps domain catalogs (layout, inputs, charts, TKCode.Arc.Special) decoupled as the component library grows.
/// </summary>
internal interface IUiComponentCatalog
{
    void Register(IDictionary<string, IUiComponent> registry);
}

/// <summary>
/// Extension catalog for <c>TKCode.Arc.Special</c> visualizations (such as <c>ServerRack</c> once a
/// <c>TKCode.Arc.Special</c> preview/release containing <c>ServerRack</c> is published to NuGet).
/// </summary>
internal sealed class SpecialComponents : IUiComponentCatalog
{
    public void Register(IDictionary<string, IUiComponent> registry)
    {
        // ServerRack (https://docs.tkcode.si/components/server-rack.md) will be registered here as
        // registry["ServerRack"] = new ServerRackComponent(); together with AppSetup.UseArcSpecial(s => s.UseServerRack())
        // and EnvModule capability "ui.serverRack" once TKCode.Arc.Special > 1.3.3 ships ServerRack on NuGet.
    }
}

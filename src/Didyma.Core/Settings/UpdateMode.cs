namespace Didyma.Core.Settings;

/// <summary>What Didyma does about a newer version of itself.</summary>
public enum UpdateMode
{
    /// <summary>Says so in SSMS and offers to install it.</summary>
    Notify,

    /// <summary>Downloads it and installs it when SSMS closes.</summary>
    Automatic,

    /// <summary>Never looks, except when asked to on the About page.</summary>
    Off,
}
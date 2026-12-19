namespace HardwareTest.Core.Settings;

/// Explicit hardware signing backend; no automatic provider substitution.
public enum PhysicalSigningBackend { Disabled, Pkcs11, Windows }

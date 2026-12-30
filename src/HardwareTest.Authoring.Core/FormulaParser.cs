using HardwareTest.FormulaEngine;

namespace HardwareTest.Authoring;

/// Reports formula text errors as authoring findings. The syntax itself is shared with the bench.
public static class FormulaParser
{
    /// Fail closed on unknown syntax or functions (including fft). filter/filtfilt are registered.
    public static FormulaAst Parse(string source)
    {
        try
        {
            return FormulaSyntax.Parse(source);
        }
        catch (FormulaException ex)
        {
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaParse}: {ex.Message}.", ex);
        }
    }

    /// Parse without throwing. On failure, `errorMessage` is the FORMULA_PARSE text.
    public static bool TryParse(string source, out FormulaAst? ast, out string? errorMessage)
    {
        errorMessage = null;
        ast = null;
        try
        {
            ast = Parse(source);
            return true;
        }
        catch (AuthoringWorkspaceException ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }
}

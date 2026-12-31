namespace HearthSearch.Core.Configuration;

/// <summary>
/// An options instance that can report its own invalid values.
/// </summary>
public interface IValidatableOptions
{
    /// <summary>
    /// Returns a description of each invalid value, or an empty sequence when the options are valid.
    /// </summary>
    IEnumerable<string> Validate();
}

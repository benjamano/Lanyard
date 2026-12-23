namespace Lanyard.App.Components.Shows;

/// <summary>What NewShowDialog returns: the new show's name and the ShowTemplates key to start from.</summary>
public sealed record NewShowChoice(string Name, string TemplateKey);

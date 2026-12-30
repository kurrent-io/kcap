namespace Capacitor.App.ViewModels;

/// One field of an answer a page wants to send. Name and value stay apart, so a value holding line breaks cannot pass for another field.
public sealed record PageAnswerField(string Name, string Value);

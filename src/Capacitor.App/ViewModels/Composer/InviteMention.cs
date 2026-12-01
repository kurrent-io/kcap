namespace Capacitor.App.ViewModels.Composer;

/// A harness the conversation's daemon offers that is not in the conversation: picking it with @ invites it, then asks it.
public sealed record InviteMention(string Vendor, string Display);

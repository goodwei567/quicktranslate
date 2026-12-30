namespace QuickTranslate.Models;

public sealed record ChatMessage(string Role, string Content, byte[]? ScreenshotPng = null);

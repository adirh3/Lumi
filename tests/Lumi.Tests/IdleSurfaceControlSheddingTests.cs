using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class IdleSurfaceControlSheddingTests
{
    [Fact]
    public async Task EvenTheNewestIdleSurface_ReleasesVisualsAndCanReopenTheSameTurns()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var chatA = CreateChat("A");
            var chatB = CreateChat("B");
            var chatC = CreateChat("C");

            var dataStore = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats = [chatA, chatB, chatC]
            });
            using var registry = new ChatSurfaceRegistry();
            using var sessionStore = new ChatSessionStore(
                dataStore,
                TestCopilot.Shared,
                registry,
                LoadTranscript,
                maxIdleCachedSurfaces: 8);

            var viewport = new TranscriptViewport();
            var window = new Window { Width = 600, Height = 480, Content = new StrataChatShell { Transcript = viewport } };
            window.DataTemplates.Add(new FuncDataTemplate<TranscriptItem>((_, _) => new Border { Height = 70 }));
            window.Show();
            try
            {
                var surface = await ShowAsync(chatA);
                var first = viewport.Realized.First();
                var turn = first.Turn!;
                foreach (var next in new[] { chatB, chatC, chatA })
                {
                    var old = viewport.Realized.ToArray();
                    var previous = (ChatViewModel)viewport.DataContext!;
                    sessionStore.Release(previous);
                    await ShowAsync(next);
                    Assert.All(old, row => Assert.Empty(row.Children));
                    Assert.All(previous.TranscriptTurns, t => Assert.False(t.IsViewportActive));
                }
                Assert.Same(surface, viewport.DataContext);
                Assert.Same(turn, viewport.Realized.First().Turn);
                Assert.NotSame(first, viewport.Find(turn));
                Assert.True(turn.IsViewportActive);
            }
            finally { window.Close(); }

            async Task<ChatViewModel> ShowAsync(Chat chat)
            {
                var current = await sessionStore.AcquireChatAsync(chat);
                viewport.DataContext = current;
                for (var attempt = 0; attempt < 30; attempt++)
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                    if (!viewport.HasPendingWork) break;
                }
                Assert.False(viewport.HasPendingWork);
                Assert.NotEmpty(viewport.Children);
                Assert.All(viewport.Realized, row => Assert.NotEmpty(row.Children));
                return current;
            }
        }, CancellationToken.None);
    }

    private static Task LoadTranscript(ChatViewModel surface, Chat chat)
    {
        surface.CurrentChat = chat;
        surface.Messages.Clear();
        foreach (var message in chat.Messages)
            surface.Messages.Add(new ChatMessageViewModel(message));
        surface.RebuildTranscript();
        return Task.CompletedTask;
    }

    private static Chat CreateChat(string title)
    {
        var chat = new Chat { Title = title };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = $"question in {title}" });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = $"answer in {title}" });
        return chat;
    }
}

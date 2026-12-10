#if DEBUG
using Android.Content;
using Java.Lang;
using Uri = Android.Net.Uri;

namespace Lumi.Mobile.Android;

/// <summary>Native Intent regressions, run with adb's lumi.share_regressions Debug launch extra.</summary>
internal static class AndroidShareIntentRegressionChecks
{
    internal static void Run()
    {
        var context = global::Android.App.Application.Context;
        var resolver = context.ContentResolver!;
        var package = context.PackageName!;
        var valid = Uri.Parse("content://lumi.share.qa/valid.txt")!;
        var unsupported = Uri.Parse("file:///not-shared.txt")!;

        using (var intent = new Intent(Intent.ActionSend))
        {
            intent.PutExtra(Intent.ExtraText, "Keep this text");
            intent.ClipData = new ClipData("files", ["text/plain"], new ClipData.Item(valid));
            intent.ClipData.AddItem(new ClipData.Item(unsupported));
            intent.ClipData.AddItem(new ClipData.Item(Uri.Parse($"content://{package}.files/private.txt")!));
            intent.ClipData.AddItem(new ClipData.Item(Uri.Parse("content://lumi.share.qa/after-rejection.txt")!));
            var share = AndroidShareIntent.Read(intent, resolver, package);
            Require(share.Text == "Keep this text" && share.Files.Count == 2 && share.Error is not null,
                "One rejected URI discarded valid files or text.");
            Require(share.Error is { } error && error.Contains("not-shared.txt") && error.Contains("private.txt"),
                "Rejected files were not reported individually.");
        }

        using (var intent = new Intent(Intent.ActionSendMultiple))
        {
            intent.PutCharSequenceArrayListExtra(Intent.ExtraText,
                new List<ICharSequence> { new Java.Lang.String("First caption"), new Java.Lang.String("Second caption") });
            intent.ClipData = new ClipData("files", ["text/plain"], new ClipData.Item("First caption", null, null, valid));
            intent.ClipData.AddItem(new ClipData.Item("Clip caption", null, null, Uri.Parse("content://lumi.share.qa/second.txt")));
            var share = AndroidShareIntent.Read(intent, resolver, package);
            Require(share.Text == "First caption\n\nSecond caption\n\nClip caption" && share.Files.Count == 2,
                "List or ClipData captions were lost or duplicated alongside files.");
        }

        using (var intent = new Intent(Intent.ActionSendMultiple))
        {
            intent.ClipData = new ClipData("files", ["text/plain"], new ClipData.Item("Only clip caption", null, null, valid));
            intent.ClipData.AddItem(new ClipData.Item("Only clip caption", null, null,
                Uri.Parse("content://lumi.share.qa/repeated-clip.txt")));
            var share = AndroidShareIntent.Read(intent, resolver, package);
            Require(share.Text == "Only clip caption\n\nOnly clip caption" && share.Files.Count == 2,
                "ClipData captions were dropped or collapsed because the share contains files.");
        }

        using (var intent = new Intent(Intent.ActionSendMultiple))
        {
            intent.PutCharSequenceArrayListExtra(Intent.ExtraText,
                new List<ICharSequence> { new Java.Lang.String("Same caption"), new Java.Lang.String("Same caption") });
            var share = AndroidShareIntent.Read(intent, resolver, package);
            Require(share.Text == "Same caption\n\nSame caption", "An intentional repeated list caption was lost.");
        }

        using (var intent = new Intent(Intent.ActionSend))
        {
            intent.ClipData = new ClipData("files", ["text/plain"], new ClipData.Item(unsupported));
            var share = AndroidShareIntent.Read(intent, resolver, package);
            Require(share.Files.Count == 0 && share.Error is not null && share.HasContent,
                "An entirely rejected share has no visible error.");
        }

        global::Android.Util.Log.Info("LumiShareTests", "LUMI_SHARE_INTENT_REGRESSIONS_OK cases=5");
    }

    private static void Require(bool condition, string error)
    {
        if (!condition)
            throw new InvalidOperationException(error);
    }
}
#endif

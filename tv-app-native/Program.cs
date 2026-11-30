// HA Notify, native version for TVs where webapis.postPlainNotification shows nothing (Tizen 6.5).
// Same HTTP API as tv-app on port 8099:
//   GET  /health                           -> {"ok":true}
//   POST /notify {title, message, timeout} -> a card in the top-right corner, over the running app
// The overlay window is created once and stays shown. Showing a new window makes the TV bring
// this app to the front and send the playing app to the background, so a message only resizes
// the window and fills in the text.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Timer = Tizen.NUI.Timer;

namespace HaNotify
{
    [DataContract]
    internal sealed class Message
    {
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "message")] public string Text { get; set; }
        [DataMember(Name = "timeout")] public double? Timeout { get; set; }
    }

    internal sealed class App : NUIApplication
    {
        private const int Port = 8099;
        private const int MaxBody = 65536;
        private const int CardWidth = 760, CardHeight = 170, Margin = 60;

        private readonly ConcurrentQueue<Message> inbox = new ConcurrentQueue<Message>();
        private Window overlay;
        private View card;
        private TextLabel title, text;
        private Timer pump, hide;

        protected override void OnCreate()
        {
            base.OnCreate();
            var main = GetDefaultWindow();
            main.BackgroundColor = Color.Transparent;
            main.SetTransparency(true);
            main.SetOpaqueState(false);
            main.SetAcceptFocus(false);
            main.Lower();
            CreateOverlay();
            new Thread(Serve) { IsBackground = true }.Start();
            pump = new Timer(100);
            pump.Tick += (s, e) => { if (inbox.TryDequeue(out var m)) Show(m); return true; };
            pump.Start();
            hide = new Timer(10000);
            hide.Tick += (s, e) => { card.Opacity = 0.0f; overlay.WindowSize = new Size2D(1, 1); return false; };
        }

        private void CreateOverlay()
        {
            var screen = Window.Instance.WindowSize;
            overlay = new Window("HA Notify", new Rectangle(screen.Width - CardWidth - Margin, Margin, 1, 1), true);
            overlay.Type = WindowType.Notification;
            overlay.BackgroundColor = Color.Transparent;
            overlay.SetTransparency(true);
            overlay.SetOpaqueState(false);
            overlay.SetAcceptFocus(false);
            overlay.SetNotificationLevel(NotificationLevel.Top);
            card = new View { Size = new Size(CardWidth, CardHeight), BackgroundColor = new Color(0.08f, 0.09f, 0.11f, 0.92f), CornerRadius = 24.0f, Opacity = 0.0f };
            title = new TextLabel { Position = new Position(36, 24), Size = new Size(CardWidth - 72, 52), PointSize = 30.0f, TextColor = Color.White };
            text = new TextLabel { Position = new Position(36, 84), Size = new Size(CardWidth - 72, 64), PointSize = 22.0f, TextColor = new Color(0.85f, 0.87f, 0.9f, 1.0f), MultiLine = true };
            card.Add(title);
            card.Add(text);
            overlay.Add(card);
            overlay.Show();
        }

        private void Show(Message m)
        {
            hide.Stop();
            title.Text = string.IsNullOrEmpty(m.Title) ? "Home Assistant" : m.Title;
            text.Text = m.Text ?? "";
            overlay.WindowSize = new Size2D(CardWidth, CardHeight);
            card.Opacity = 1.0f;
            overlay.Raise();
            var seconds = m.Timeout is double t && t > 0 ? Math.Min(t, 60) : 10;
            hide.Interval = (uint)(seconds * 1000);
            hide.Start();
        }

        private void Serve()
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://*:{Port}/");
            listener.Start();
            while (true)
            {
                var ctx = listener.GetContext();
                ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            try
            {
                var path = ctx.Request.Url.AbsolutePath;
                if (ctx.Request.HttpMethod == "GET" && path == "/health") Reply(ctx, 200, "{\"ok\":true}");
                else if (ctx.Request.HttpMethod == "POST" && path == "/notify") Notify(ctx);
                else Reply(ctx, 404, "{\"ok\":false,\"error\":\"not found\"}");
            }
            catch (Exception e)
            {
                Tizen.Log.Error("HANotify", e.ToString());
                try { ctx.Response.Abort(); } catch (Exception) { }
            }
        }

        private void Notify(HttpListenerContext ctx)
        {
            var body = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = ctx.Request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                body.Write(buffer, 0, read);
                if (body.Length > MaxBody) { Reply(ctx, 413, "{\"ok\":false,\"error\":\"too large\"}"); return; }
            }
            body.Position = 0;
            Message m;
            try { m = (Message)new DataContractJsonSerializer(typeof(Message)).ReadObject(body); }
            catch (SerializationException) { Reply(ctx, 400, "{\"ok\":false,\"error\":\"bad json\"}"); return; }
            inbox.Enqueue(m ?? new Message());
            Reply(ctx, 200, "{\"ok\":true,\"error\":null}");
        }

        private static void Reply(HttpListenerContext ctx, int status, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.Close();
        }

        private static void Main(string[] args) => new App().Run(args);
    }
}

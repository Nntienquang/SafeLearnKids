"""Exercise Sprint 3 content sources (US-17 to US-22) against the built root app and real SQL.

A local fake YouTube serves both the public feed and the Data API, so no internet or real key is used.
Build first. Removes only the sources, videos, lessons, keywords and accounts it creates.
"""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
from pathlib import Path
import socket
import sys
import tempfile
import threading
import time
import urllib.parse
import uuid


sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("auth_smoke", Path(__file__).with_name("smoke-sql-auth.py"))
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)
check, sql = smoke.check, smoke.sql
# sqlcmd prints in the console code page, so Vietnamese text is compared inside SQL, not read back.

RUN = uuid.uuid4().hex
ADMIN = f"sql-smoke-src-admin-{RUN}@example.invalid"
PARENT = f"sql-smoke-src-parent-{RUN}@example.invalid"
OTHER = f"sql-smoke-src-other-{RUN}@example.invalid"
PASSWORD = f"SourceTest1{RUN}"
KEY = f"TESTKEY{RUN}"
KEYWORD = f"tukhoa{RUN[:8]}"
PLAYLIST = f"PLsmoke{RUN[:20]}"
MISSING = f"PLmissing{RUN[:18]}"
QUOTA = f"PLquota{RUN[:20]}"
CHANNEL = "UC" + RUN[:22]
UPLOADS = "UU" + RUN[:22]
VIDEOS = [f"v{RUN[i:i + 10]}" for i in (0, 10, 20)]
API_VIDEOS = [f"a{RUN[i:i + 10]}" for i in (0, 7, 14)]
TAG = f"src-{RUN[:12]}"
SINGLE, NOEMBED, GONE, BADWORD, QUICK = (f"{letter}{RUN[i:i + 10]}" for letter, i in (("s", 1), ("n", 3), ("g", 5), ("b", 7), ("q", 9)))
API_SINGLE, API_GONE = f"k{RUN[11:21]}", f"m{RUN[13:23]}"
SINGLES = [SINGLE, NOEMBED, GONE, BADWORD, QUICK, API_SINGLE, API_GONE]
created_urls = []


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


FEED = """<?xml version="1.0" encoding="UTF-8"?>
<feed xmlns:yt="http://www.youtube.com/xml/schemas/2015" xmlns:media="http://search.yahoo.com/mrss/" xmlns="http://www.w3.org/2005/Atom">
{entries}
</feed>"""
ENTRY = """<entry><yt:videoId>{id}</yt:videoId><title>{title}</title><published>2026-10-0{day}T08:00:00+00:00</published>
<media:group><media:thumbnail url="https://evil.example/x.jpg"/></media:group></entry>"""


class FakeYouTube(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, status, body, kind):
        data = body.encode()
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        url = urllib.parse.urlsplit(self.path)
        query = dict(urllib.parse.parse_qsl(url.query))
        if url.path == "/feeds/videos.xml":
            if query.get("playlist_id") != PLAYLIST:
                return self.reply(404, "", "text/plain")
            titles = ["Học đếm số cho bé", f"Video có {KEYWORD} lạ", "Bài hát thiếu nhi"]
            entries = "\n".join(ENTRY.format(id=id, title=title, day=i + 1) for i, (id, title) in enumerate(zip(VIDEOS, titles)))
            return self.reply(200, FEED.format(entries=entries), "application/atom+xml")
        if url.path == "/oembed":
            video = urllib.parse.parse_qs(urllib.parse.urlsplit(query.get("url", "")).query).get("v", [""])[0]
            if video == NOEMBED:
                return self.reply(401, "Unauthorized", "text/plain")
            if video not in (SINGLE, BADWORD, QUICK):
                return self.reply(404, "Not Found", "text/plain")
            title = f"Video có {KEYWORD}" if video == BADWORD else f"Bài hát lẻ {video}"
            return self.reply(200, json.dumps({"title": title, "author_name": "Kenh le", "type": "video"}), "application/json")
        if url.path.startswith("/v3/"):
            if query.get("key") != KEY:
                return self.reply(400, json.dumps({"error": "bad key"}), "application/json")
            if url.path == "/v3/channels" and query.get("id") == CHANNEL:
                return self.reply(200, json.dumps({"items": [{"contentDetails": {"relatedPlaylists": {"uploads": UPLOADS}}}]}), "application/json")
            if url.path == "/v3/playlistItems":
                if query.get("playlistId") == QUOTA:
                    return self.reply(403, json.dumps({"error": "quota"}), "application/json")
                if query.get("playlistId") != UPLOADS:
                    return self.reply(404, "{}", "application/json")
                first = "pageToken" not in query
                ids = API_VIDEOS[:2] if first else API_VIDEOS[2:]
                body = {"items": [{"snippet": {"title": f"Toán lớp 1 phần {id}"}, "contentDetails": {"videoId": id, "videoPublishedAt": "2026-10-05T08:00:00Z"}} for id in ids]}
                if first:
                    body["nextPageToken"] = "page2"
                return self.reply(200, json.dumps(body), "application/json")
            if url.path == "/v3/videos":
                items = [{"id": id, "contentDetails": {"duration": "PT4M5S"}, "status": {"embeddable": id != API_VIDEOS[2]},
                          "snippet": {"title": f"Video API {id}", "channelTitle": "Kenh API", "publishedAt": "2026-10-06T08:00:00Z"}}
                         for id in query.get("id", "").split(",") if id != API_GONE]
                return self.reply(200, json.dumps({"items": items}), "application/json")
        self.reply(404, "", "text/plain")


def register(directory, url, email, name):
    client = smoke.Client(url)
    status, _, _ = client.post_form("/register", {"FullName": name, "Email": email, "Password": PASSWORD, "ConfirmPassword": PASSWORD, "Agree": "true"})
    check(status == 302 and smoke.confirm(client, smoke.mail_link(directory, email, "/confirm-email"))[0] == 302, f"registers {name}")


def form(client, page, path, pairs=()):
    token = smoke.token_from(client.request(page)[2])
    return client.request(path, list(pairs) + [("__RequestVerificationToken", token)])


def wait_sync(where, seconds=60):
    """Syncs run in the background: wait until the worker has cleared every mark."""
    deadline = time.monotonic() + seconds
    while sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE ({where}) AND SyncRequestedAt IS NOT NULL;") != "0":
        if time.monotonic() > deadline:
            raise AssertionError(f"background sync did not finish: {where}")
        time.sleep(0.3)


def sync(admin, source):
    page = f"/admin-sources/{source}"
    status = form(admin, page, f"{page}/sync")[0]
    wait_sync(f"Id={source}")
    return status


def source_id(external):
    return sql(f"SELECT Id FROM dbo.ContentSources WHERE ExternalId=N'{external}';")


def add_source(admin, url, name):
    created_urls.append(url)
    return form(admin, "/admin-sources/new", "/admin-sources/new", [("Url", url), ("Name", name), ("Description", "Nguồn thử cho bé học")])


def video_status(video):
    return sql(f"SELECT Status FROM dbo.SourceVideos WHERE VideoId=N'{video}';")


def seen_source(source):
    """The status the admin's page showed, posted back so a stale decision is refused (BUG-010)."""
    return ("from", sql(f"SELECT Status FROM dbo.ContentSources WHERE Id={source};"))


def seen_video(video):
    return ("from", sql(f"SELECT Status FROM dbo.SourceVideos WHERE Id={video};"))


def feed_checks(url, directory):
    with smoke.running_app(url, directory, {"YouTube__FeedBaseUrl": FAKE + "/feeds/videos.xml", "YouTube__ApiKey": ""}) as anonymous:
        for email, name in ((ADMIN, "Source admin"), (PARENT, "Source parent"), (OTHER, "Source other")):
            register(directory, url, email, name)
        admin_id = sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{ADMIN}';")
        sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{admin_id}';")
        sql(f"INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{admin_id}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        sql(f"INSERT dbo.BlockedKeywords(Keyword, CreatedById, CreatedAt) VALUES (N'{KEYWORD}', N'{admin_id}', SYSUTCDATETIME());")
        admin, parent, other = smoke.Client(url), smoke.Client(url), smoke.Client(url)
        for client, email in ((admin, ADMIN), (parent, PARENT), (other, OTHER)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")

        check(anonymous.request("/admin-curate")[0] == 302 and "/error/403" in parent.request("/admin-videos")[1].get("Location", ""), "only admins open source management")
        check(add_source(admin, "javascript:alert(1)", "Xấu")[0] == 200, "non-web links are refused")
        status, _, body = add_source(admin, "https://www.youtube.com/@kenhthu", "Kênh tên")
        check(status == 200 and "Chia sẻ" in body, "channel handles get a hint to use the channel id")
        check(add_source(admin, f"https://www.youtube.com/watch?v=abc&list={PLAYLIST}", "Danh sách thử")[0] == 302
              and sql(f"SELECT Platform + N'|' + Status FROM dbo.ContentSources WHERE ExternalId=N'{PLAYLIST}';") == "YouTubePlaylist|Suggested", "Admin adds a playlist as a pending source")
        playlist = source_id(PLAYLIST)
        check(add_source(admin, f"https://youtube.com/playlist?list={PLAYLIST}", "Trùng")[0] == 200
              and sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE ExternalId=N'{PLAYLIST}';") == "1", "the same source cannot be added twice")
        site_url = f"https://example.org/hoc-{RUN[:8]}"
        add_source(admin, site_url, "Website thử")
        website = sql(f"SELECT Id FROM dbo.ContentSources WHERE Url=N'{site_url}';")
        check(website != "" and sql(f"SELECT Platform FROM dbo.ContentSources WHERE Id={website};") == "Website", "websites are recorded")
        add_source(admin, f"https://www.youtube.com/playlist?list={MISSING}", "Không tồn tại")
        missing = source_id(MISSING)

        page = f"/admin-sources/{playlist}"
        status = form(admin, page, f"{page}/sync")[0]
        check(status == 302 and sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={playlist} AND SyncRequestedAt IS NOT NULL;") in ("0", "1"),
              "Admin starts a sync; it is queued for the background worker")
        check("Đang đồng bộ" in admin.request(page)[2] or sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={playlist} AND LastSyncedAt IS NOT NULL;") == "1",
              "while it runs the source page says it is syncing")
        wait_sync(f"Id={playlist}")
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={playlist} AND LastSyncResult IS NOT NULL;") == "1"
              and "Lần đồng bộ gần nhất" in admin.request(page)[2], "the worker records the outcome and the page shows it")
        check(sql(f"SELECT COUNT(*) FROM dbo.SourceVideoSources WHERE SourceId={playlist};") == "3" and video_status(VIDEOS[0]) == "Pending", "new videos wait for review")
        check(video_status(VIDEOS[1]) == "Blocked" and sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId=N'{VIDEOS[1]}' AND ReviewNote LIKE N'%{KEYWORD}%';") == "1", "a title with a blocked keyword is blocked automatically")
        check(sql(f"SELECT ThumbnailUrl FROM dbo.SourceVideos WHERE VideoId=N'{VIDEOS[0]}';") == f"https://i.ytimg.com/vi/{VIDEOS[0]}/hqdefault.jpg", "thumbnails use YouTube's image host, not the feed's URL")
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={playlist} AND LastSyncedAt IS NOT NULL AND LastSyncError IS NULL;") == "1", "the sync time is recorded")
        sync(admin, playlist)
        check(sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId IN (N'{VIDEOS[0]}', N'{VIDEOS[1]}', N'{VIDEOS[2]}');") == "3", "syncing again adds no duplicates")
        sync(admin, website)
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={website} AND LastSyncError LIKE N'%website%';") == "1", "websites are not fetched")
        sync(admin, missing)
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={missing} AND LastSyncError IS NOT NULL;") == "1"
              and "Đồng bộ chưa thành công" in admin.request(f"/admin-sources/{missing}")[2], "a missing playlist reports the error")

        check(form(admin, page, f"{page}/assess")[0] == 302 and sql(f"SELECT ModelName + N'|' + Status FROM dbo.CurationSuggestions WHERE SourceId={playlist};") == "rule-v1|Pending",
              "the rule engine scores the source")
        score = float(sql(f"SELECT Score FROM dbo.CurationSuggestions WHERE SourceId={playlist};"))
        check(score < 75 and "Đây chỉ là gợi ý" in admin.request(page)[2], "the blocked keyword lowers the score and the page says admins decide")
        check(form(admin, page, f"{page}/status", [("to", "Rejected"), ("note", ""), seen_source(playlist)])[0] == 302
              and sql(f"SELECT Status FROM dbo.ContentSources WHERE Id={playlist};") == "Suggested", "rejecting needs a reason")
        check(form(admin, page, f"{page}/status", [("to", "Suspended"), ("note", "Cu"), ("from", "Approved")])[0] == 302
              and sql(f"SELECT Status FROM dbo.ContentSources WHERE Id={playlist};") == "Suggested", "a decision made on a stale page is refused (BUG-010)")
        check(form(admin, page, f"{page}/status", [("to", "Approved"), seen_source(playlist)])[0] == 302
              and sql(f"SELECT Status FROM dbo.ContentSources WHERE Id={playlist} AND ReviewedById IS NOT NULL;") == "Approved", "Admin approves the source")
        check(sql(f"SELECT Status FROM dbo.CurationSuggestions WHERE SourceId={playlist};") == "Dismissed", "approving against a low score closes the suggestion as dismissed")

        videos = "/admin-videos"
        video0 = sql(f"SELECT Id FROM dbo.SourceVideos WHERE VideoId=N'{VIDEOS[0]}';")
        check(form(admin, videos, f"/admin-videos/{video0}/status", [("to", "Blocked"), ("note", ""), seen_video(video0)])[0] == 302 and video_status(VIDEOS[0]) == "Pending", "blocking a video needs a reason")
        check(form(admin, videos, f"/admin-videos/{video0}/status", [("to", "Approved"), ("back", "https://evil.example/"), seen_video(video0)])[1].get("Location", "").startswith("/admin-videos")
              and video_status(VIDEOS[0]) == "Approved", "Admin approves a video and is never redirected off-site")
        queue = admin.request(f"/admin-videos?source={playlist}")[2]
        check(VIDEOS[2] in queue and VIDEOS[0] not in queue, "the review queue lists pending videos")
        # Bulk review: the row boxes join one form; blocking still needs a reason, the result is audited once.
        check('form="video-bulk"' in queue and 'id="video-bulk"' in queue, "the queue offers ticking several videos")
        video2 = sql(f"SELECT Id FROM dbo.SourceVideos WHERE VideoId=N'{VIDEOS[2]}';")
        bulk = lambda *pairs: form(admin, "/admin-videos", "/admin-videos/bulk", [("back", f"/admin-videos?source={playlist}"), *pairs])
        check(bulk(("to", "Approved"))[0] == 302 and video_status(VIDEOS[2]) == "Pending", "a bulk action without ticked videos changes nothing")
        check(bulk(("ids", video2), ("ids", video0), ("to", "Blocked"), ("note", ""))[0] == 302
              and video_status(VIDEOS[2]) == "Pending" and video_status(VIDEOS[0]) == "Approved", "blocking in bulk needs a reason")
        check(bulk(("ids", video2), ("ids", video0), ("to", "Blocked"), ("note", "Thử chặn hàng loạt"))[0] == 302
              and video_status(VIDEOS[2]) == "Blocked" and video_status(VIDEOS[0]) == "Blocked"
              and sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE Id IN ({video2}, {video0}) AND ReviewedById IS NOT NULL;") == "2",
              "the admin blocks two ticked videos at once")
        check(bulk(("ids", video2), ("ids", video0), ("to", "Approved"))[0] == 302
              and video_status(VIDEOS[2]) == "Approved" and video_status(VIDEOS[0]) == "Approved"
              and sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE Id IN ({video2}, {video0}) AND ReviewNote IS NULL;") == "2",
              "approving in bulk clears the block reason")
        check(sql(f"SELECT COUNT(*) FROM dbo.AuditLogs WHERE Action=N'BulkVideoStatus' AND ActorId=(SELECT Id FROM dbo.Users WHERE Email=N'{ADMIN}');") == "2",
              "each bulk action is logged once")
        # Ids that cannot exist, so a missing limit could never touch real videos.
        bulk(*[("ids", str(2_000_000_000 + i)) for i in range(201)], ("to", "Approved"))
        check("tối đa 200 video" in admin.request(f"/admin-videos?source={playlist}")[2], "more than 200 videos at once is refused")
        form(admin, "/admin-videos", f"/admin-videos/{video2}/status", [("to", "Pending"), seen_video(video2)])
        check(video_status(VIDEOS[2]) == "Pending", "the queue is back as before")

        sql("INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, Summary, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt, PublishedAt) "
            f"SELECT TOP 1 sg.SubjectId, sg.GradeLevelId, N'{TAG}', N'Bài thử nguồn', N'Video', 5, 99, N'Published', N'{admin_id}', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME() "
            "FROM dbo.SubjectGrades sg JOIN dbo.Subjects s ON s.Id=sg.SubjectId WHERE s.IsActive=1;")
        lesson = sql(f"SELECT Id FROM dbo.Lessons WHERE Title=N'{TAG}';")
        # The content form only appears when editing a saved lesson; use the test's own one, so a blank database works too (BUG-065).
        check(f'<option value="{video0}">' in admin.request(f"/admin-lesson/{lesson}", raw=True)[2], "lesson editors can pick the approved video")
        sql(f"INSERT dbo.LessonContents(LessonId, ContentKind, Title, SourceVideoId, SortOrder) VALUES ({lesson}, N'Video', N'Video thử', {video0}, 1);")
        detail = f"/lesson-detail/{lesson}"
        embedded = lambda client: f"embed/{VIDEOS[0]}" in client.request(detail, raw=True)[2]
        check(embedded(parent) and embedded(other), "families see an approved video from an approved source")

        sources = "/sources"
        status, _, body = parent.request(sources)
        check(status == 200 and "Danh sách thử" in body and "Website thử" not in body, "parents see approved sources only")
        check(form(parent, sources, f"/sources/{playlist}/block")[0] == 302
              and sql(f"SELECT ps.Status FROM dbo.ParentSources ps JOIN dbo.Users u ON u.Id=ps.ParentId WHERE u.Email=N'{PARENT}' AND ps.SourceId={playlist};") == "Blocked",
              "a parent blocks a source for the family")
        check(not embedded(parent) and embedded(other), "the block hides the source's video for that family only")
        check(form(parent, sources, f"/sources/{playlist}/allow")[0] == 302 and embedded(parent), "the family can allow it again")
        check(form(parent, sources, f"/sources/{website}/block")[0] == 404, "families cannot choose sources the admins have not approved")
        check(parent.request(f"/sources/{playlist}/block", {})[0] == 400, "family choices require CSRF")

        suggest = lambda client, link, name: form(client, sources, "/sources/suggest", [("Suggest.Url", link), ("Suggest.Name", name), ("Suggest.Description", "Bé thích")])
        check(suggest(parent, "notalink", "Sai")[0] == 200, "a bad suggestion link is refused")
        status, _, body = suggest(parent, f"https://www.youtube.com/playlist?list={PLAYLIST}", "Trùng")
        check(status == 200 and "đã được duyệt" in body, "suggesting an approved source says it is already there")
        mine = [f"PLmine{i}{RUN[:18]}" for i in range(6)]
        created_urls.extend(f"https://www.youtube.com/playlist?list={item}" for item in mine)
        for item in mine[:5]:
            suggest(parent, f"https://www.youtube.com/playlist?list={item}", "Đề xuất " + item[-4:])
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources cs JOIN dbo.Users u ON u.Id=cs.SuggestedById WHERE u.Email=N'{PARENT}' AND cs.Status=N'Suggested';") == "5",
              "parents suggest new sources for review")
        check(suggest(parent, f"https://www.youtube.com/playlist?list={mine[5]}", "Quá nhiều")[0] == 200 and source_id(mine[5]) == "", "pending suggestions per family are limited")
        check(PARENT in admin.request("/admin-curate?status=Suggested")[2], "admins see who suggested a source")
        first = source_id(mine[0])
        form(admin, f"/admin-sources/{first}", f"/admin-sources/{first}/status", [("to", "Rejected"), ("note", "Không phù hợp lứa tuổi"), seen_source(first)])
        check("Không phù hợp lứa tuổi" in parent.request(sources)[2], "the family sees why its suggestion was rejected")

        check(form(admin, page, f"{page}/delete")[0] == 302 and source_id(PLAYLIST) == playlist, "an approved source cannot be deleted")
        check(form(admin, page, f"{page}/status", [("to", "Suspended"), ("note", "Kiểm tra lại"), seen_source(playlist)])[0] == 302
              and sql(f"SELECT Status FROM dbo.ContentSources WHERE Id={playlist};") == "Suspended", "Admin suspends the source")
        check(not embedded(parent) and not embedded(other), "videos of a suspended source stop playing")
        check("nguồn bị tạm ngưng" in admin.request(f"/admin-lesson/{lesson}")[2], "the lesson editor flags the unavailable video")
        check(form(admin, page, f"{page}/delete")[0] == 302 and source_id(PLAYLIST) == "", "a suspended source can be deleted")
        check(sql(f"SELECT COUNT(*) FROM dbo.ParentSources WHERE SourceId={playlist};") == "0"
              and video_status(VIDEOS[0]) == "Blocked", "deleting a source removes family choices and keeps its videos, blocked (BUG-004)")
        sql(f"DELETE FROM dbo.Lessons WHERE Id={lesson};")
        approved = sql("SELECT COUNT(*) FROM dbo.ContentSources WHERE Status=N'Approved' AND Platform<>N'Website';")
        # Bulk sync touches sources the test did not create; keep their sync columns to restore afterwards.
        sql(f"SELECT Id, LastSyncedAt, LastSyncError, LastSyncResult, SyncRequestedAt INTO dbo.SmokeSyncBackup_{RUN[:12]} FROM dbo.ContentSources;")
        check(form(admin, "/admin-curate", "/admin-sources/sync-approved")[0] == 302, f"Admin queues all {approved} approved sources at once")
        # The app stops after this block: wait for the worker so no source is left half-synced.
        wait_sync("Status=N'Approved' AND Platform<>N'Website'", seconds=180)
        check(sql("SELECT COUNT(*) FROM dbo.ContentSources WHERE Status=N'Approved' AND Platform<>N'Website' AND SyncRequestedAt IS NOT NULL;") == "0",
              "the worker syncs the approved sources one after another")
        check(sql(f"SELECT COUNT(*) FROM dbo.AuditLogs WHERE ActorId=N'{admin_id}' AND EntityType IN (N'ContentSource', N'SourceVideo');") != "0", "source decisions are audited")


def single_checks(url, directory):
    """A single video added by link, without a key (title from oEmbed)."""
    with smoke.running_app(url, directory, {"YouTube__OEmbedUrl": FAKE + "/oembed", "YouTube__ApiKey": ""}):
        admin, parent = smoke.Client(url), smoke.Client(url)
        for client, email in ((admin, ADMIN), (parent, PARENT)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in to the single-video run")
        videos = "/admin-videos"
        add = lambda link, *extra: form(admin, videos, "/admin-videos/add", [("url", link), *extra])
        count = lambda video: sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId=N'{video}';")
        check(admin.request(videos)[0] == 200 and "Thêm video lẻ" in admin.request(videos)[2], "the review page offers adding a single video")
        check(admin.request("/admin-videos/add", [("url", f"https://youtu.be/{SINGLE}")])[0] == 400 and count(SINGLE) == "0", "adding a video requires CSRF")
        check(form(parent, "/library", "/admin-videos/add", [("url", f"https://youtu.be/{SINGLE}")])[0] in (302, 403) and count(SINGLE) == "0",
              "parents cannot add videos")
        add(f"https://www.youtube.com/channel/{CHANNEL}")
        check("liên kết của một video" in admin.request(videos)[2], "a channel link is not a single video")
        status, headers, _ = add(f"https://youtu.be/{SINGLE}?t=42")
        check(status == 302 and video_status(SINGLE) == "Pending", "a youtu.be link adds the video, waiting for review")
        # The title is Vietnamese; sqlcmd prints in the console code page, so compare its ASCII tail inside SQL.
        check(sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId=N'{SINGLE}' AND Title LIKE N'% {SINGLE}' AND ReviewNote LIKE N'%Kenh le%';") == "1",
              "without a key the title and channel come from oEmbed")
        check(sql(f"SELECT CASE WHEN ThumbnailUrl=N'https://i.ytimg.com/vi/{SINGLE}/hqdefault.jpg' THEN 1 ELSE 0 END FROM dbo.SourceVideos WHERE VideoId=N'{SINGLE}';") == "1"
              and sql(f"SELECT COUNT(*) FROM dbo.SourceVideoSources l JOIN dbo.SourceVideos v ON v.Id=l.SourceVideoId WHERE v.VideoId=N'{SINGLE}';") == "0",
              "the thumbnail is YouTube's own and the video belongs to no source")
        add(f"https://www.youtube.com/watch?v={SINGLE}&list=PLx")
        check(count(SINGLE) == "1" and "đã có trong hệ thống" in admin.request(f"{videos}?status=all&q={SINGLE}")[2], "adding the same video again keeps one copy")
        add(f"https://www.youtube.com/shorts/{NOEMBED}")
        check(count(NOEMBED) == "0" and "không cho phát trong trang khác" in admin.request(videos)[2], "a video that cannot be embedded is refused")
        add(f"https://m.youtube.com/watch?v={GONE}")
        check(count(GONE) == "0" and "không tìm thấy video" in admin.request(videos)[2], "a deleted or private video is refused")
        add(f"https://www.youtube.com/embed/{BADWORD}")
        check(video_status(BADWORD) == "Blocked" and sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId=N'{BADWORD}' AND ReviewNote LIKE N'%{KEYWORD}%';") == "1",
              "a title with a blocked keyword is blocked straight away")
        add(QUICK, ("approve", "true"))
        quick = sql(f"SELECT Id FROM dbo.SourceVideos WHERE VideoId=N'{QUICK}';")
        check(video_status(QUICK) == "Approved" and sql(f"SELECT CASE WHEN ReviewedById IS NOT NULL THEN 1 ELSE 0 END FROM dbo.SourceVideos WHERE VideoId=N'{QUICK}';") == "1",
              "a bare video id with approve-now is approved by the admin")
        admin_id = sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{ADMIN}';")
        sql("INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, Summary, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt) "
            f"SELECT TOP 1 sg.SubjectId, sg.GradeLevelId, N'{TAG}-single', N'Bài thử video lẻ', N'Video', 5, 99, N'Draft', N'{admin_id}', SYSUTCDATETIME(), SYSUTCDATETIME() "
            "FROM dbo.SubjectGrades sg JOIN dbo.Subjects s ON s.Id=sg.SubjectId WHERE s.IsActive=1;")
        draft = sql(f"SELECT Id FROM dbo.Lessons WHERE Title=N'{TAG}-single';")
        check(f'<option value="{quick}">' in admin.request(f"/admin-lesson/{draft}", raw=True)[2], "an approved single video can be picked in the lesson editor")
        sql(f"DELETE FROM dbo.Lessons WHERE Id={draft};")
        check(sql(f"SELECT COUNT(*) FROM dbo.AuditLogs WHERE ActorId=N'{admin_id}' AND Action=N'AddVideo';") == "3", "adding videos is audited")


def api_checks(url, directory):
    logs = []
    with smoke.running_app(url, directory, {"YouTube__ApiBaseUrl": FAKE + "/v3", "YouTube__ApiKey": KEY}, logs):
        admin = smoke.Client(url)
        check(admin.post_form("/login", {"Email": ADMIN, "Password": PASSWORD})[0] == 302, "admin signs in to the API run")
        add_source(admin, f"https://www.youtube.com/channel/{CHANNEL}", "Kênh qua API")
        channel = source_id(CHANNEL)
        check(sql(f"SELECT Platform FROM dbo.ContentSources WHERE Id={channel};") == "YouTubeChannel", "Admin adds a channel by its id")
        sync(admin, channel)
        check(sql(f"SELECT COUNT(*) FROM dbo.SourceVideoSources WHERE SourceId={channel};") == "3", "with a key, sync reads every page of the uploads playlist")
        check(sql(f"SELECT DurationSec FROM dbo.SourceVideos WHERE VideoId=N'{API_VIDEOS[0]}';") == "245", "the API sync stores durations")
        check(video_status(API_VIDEOS[2]) == "Blocked" and sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId=N'{API_VIDEOS[2]}' AND ReviewNote LIKE N'%YouTube%';") == "1",
              "videos YouTube will not embed are blocked")
        add_source(admin, f"https://www.youtube.com/playlist?list={QUOTA}", "Hết hạn mức")
        quota = source_id(QUOTA)
        sync(admin, quota)
        check("hạn mức" in admin.request(f"/admin-sources/{quota}")[2], "an exhausted quota is explained")
        form(admin, "/admin-videos", "/admin-videos/add", [("url", f"https://www.youtube.com/watch?v={API_SINGLE}")])
        check(sql(f"SELECT Title + N'|' + CAST(DurationSec AS varchar) FROM dbo.SourceVideos WHERE VideoId=N'{API_SINGLE}';") == f"Video API {API_SINGLE}|245",
              "with a key a single video gets its title and duration from the Data API")
        form(admin, "/admin-videos", "/admin-videos/add", [("url", f"https://youtu.be/{API_GONE}")])
        check(sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId=N'{API_GONE}';") == "0", "with a key an unknown video is refused")
    check(KEY not in "".join(logs), "the API key never reaches the logs")


def main():
    global FAKE
    port = free_port()
    server = ThreadingHTTPServer(("127.0.0.1", port), FakeYouTube)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    FAKE = f"http://127.0.0.1:{port}"
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            directory = Path(temporary)
            feed_checks(f"http://127.0.0.1:{free_port()}", directory)
            single_checks(f"http://127.0.0.1:{free_port()}", directory)
            api_checks(f"http://127.0.0.1:{free_port()}", directory)
    finally:
        server.shutdown()
        emails = f"N'{ADMIN}', N'{PARENT}', N'{OTHER}'"
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        externals = ", ".join(f"N'{item}'" for item in [PLAYLIST, MISSING, QUOTA, CHANNEL] + [f"PLmine{i}{RUN[:18]}" for i in range(6)])
        sql(f"IF OBJECT_ID(N'dbo.SmokeSyncBackup_{RUN[:12]}') IS NOT NULL BEGIN UPDATE s SET LastSyncedAt=b.LastSyncedAt, LastSyncError=b.LastSyncError, LastSyncResult=b.LastSyncResult, SyncRequestedAt=b.SyncRequestedAt FROM dbo.ContentSources s JOIN dbo.SmokeSyncBackup_{RUN[:12]} b ON b.Id=s.Id; DROP TABLE dbo.SmokeSyncBackup_{RUN[:12]}; END")
        sql(f"DELETE FROM dbo.Lessons WHERE Title LIKE N'{TAG}%';")
        sql(f"DELETE FROM dbo.ParentSources WHERE ParentId IN ({ids}) OR SourceId IN (SELECT Id FROM dbo.ContentSources WHERE ExternalId IN ({externals}) OR Url LIKE N'https://example.org/hoc-{RUN[:8]}%');")
        sql(f"DELETE FROM dbo.ContentSources WHERE ExternalId IN ({externals}) OR Url LIKE N'https://example.org/hoc-{RUN[:8]}%' OR SuggestedById IN ({ids});")
        video_ids = ", ".join(f"N'{item}'" for item in VIDEOS + API_VIDEOS + SINGLES)
        sql(f"DELETE FROM dbo.SourceVideos WHERE VideoId IN ({video_ids});")
        sql(f"DELETE FROM dbo.BlockedKeywords WHERE Keyword=N'{KEYWORD}';")
        sql(f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});")
        sql(f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});")
        sql(f"DELETE FROM dbo.Users WHERE Email IN ({emails});")
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0"
              and sql(f"SELECT COUNT(*) FROM dbo.SourceVideos WHERE VideoId IN ({video_ids});") == "0"
              and sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE ExternalId IN ({externals});") == "0", "generated source data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (sources + sync + videos + family choices + assessment)")


FAKE = ""

if __name__ == "__main__":
    main()

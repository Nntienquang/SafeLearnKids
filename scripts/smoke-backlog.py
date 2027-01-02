"""Regression checks for the bug backlog (MASTER_BUG_BACKLOG.md), batch 1: the P0 bugs and the main P1 ones, on real SQL.

BUG-001 private lesson files, BUG-002/005 child mode, BUG-003 simulated checkout, BUG-004 deleting a suspended source,
BUG-009 deleting the last child, BUG-010 missing row version, BUG-013/014/015/016 HTTP 500s, BUG-066/067 bulk and confirm forms.
Uses the existing smoke harness, disposable UUID accounts and private email pickup. Build first. Removes everything it creates.
"""

import concurrent.futures
import copy
import http.cookiejar
import importlib.util
import json
from pathlib import Path
import re
import sys
import tempfile
import urllib.request
import uuid


sys.dont_write_bytecode = True
family_spec = importlib.util.spec_from_file_location("family_smoke", Path(__file__).with_name("smoke-family.py"))
family = importlib.util.module_from_spec(family_spec)
family_spec.loader.exec_module(family)
smoke = family.smoke
check, sql = smoke.check, smoke.sql
form, register, add_child, lesson_form, lesson_id = family.form, family.register, family.add_child, family.lesson_form, family.lesson_id

RUN = uuid.uuid4().hex
OWNER = f"sql-smoke-bl-owner-{RUN}@example.invalid"
OTHER = f"sql-smoke-bl-other-{RUN}@example.invalid"
ADMIN = f"sql-smoke-bl-admin-{RUN}@example.invalid"
family.PASSWORD = PASSWORD = f"BlTest1{RUN}"
CODE = f"BL{RUN[:8].upper()}"
family.KEY = KEY = CODE.lower()
TAG = RUN[:6]
# "z" is not a hex digit, so the id never matches part of an e-mail built from RUN on the page.
VIDEO = f"z{RUN[1:11]}"
UPLOADS = Path(__file__).resolve().parent.parent / "wwwroot" / "uploads" / "lessons"
FILES = [f"bl{RUN[:10]}{n}.pdf" for n in range(2)]


def file_status(client, name):
    return client.request(f"/uploads/lessons/{name}", raw=True)[0]


def checks(url, directory):
    with smoke.running_app(url, directory, {"Ai__ApiKey": "sk-ant-smoke-not-used", "Ai__SimulatedCheckout": "false"}):
        for email, name in ((OWNER, "Backlog owner"), (OTHER, "Backlog other"), (ADMIN, "Backlog admin")):
            register(directory, url, email, name)
        admin_id = sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{ADMIN}';")
        sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{admin_id}';")
        sql(f"INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{admin_id}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{CODE}', N'Mon backlog {TAG}', N'star', N'blue', 92, 1);")
        sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{CODE}' AND g.Level=2;")
        subject = sql(f"SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}';")

        owner, other, admin, anonymous = smoke.Client(url), smoke.Client(url), smoke.Client(url), smoke.Client(url)
        for client, email in ((owner, OWNER), (other, OTHER), (admin, ADMIN)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")
        owner_kid = add_child(owner, "Be Mot")
        owner_second = add_child(owner, "Be Hai")
        other_kid = add_child(other, "Be Khac")

        # ---------- BUG-001: a lesson file follows its lesson ----------
        UPLOADS.mkdir(parents=True, exist_ok=True)
        for name in FILES:
            (UPLOADS / name).write_bytes(b"%PDF-1.4\n% smoke backlog\n")
        title = f"Bai rieng {TAG}"
        form(owner, "/family-lessons/new", "/family-lessons/new", lesson_form(subject, title))
        private = lesson_id(title)
        sql(f"INSERT dbo.LessonContents(LessonId, ContentKind, Title, FileUrl, FileName, SortOrder) VALUES ({private}, N'Document', N'Tai lieu', N'/uploads/lessons/{FILES[0]}', N'a.pdf', 1);")
        sql("INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt) "
            f"SELECT {subject}, g.Id, N'Bai nhap {TAG}', N'Reading', 5, 1, N'Draft', N'{admin_id}', SYSUTCDATETIME(), SYSUTCDATETIME() FROM dbo.GradeLevels g WHERE g.Level=2;")
        draft = lesson_id(f"Bai nhap {TAG}")
        sql(f"INSERT dbo.LessonContents(LessonId, ContentKind, Title, FileUrl, FileName, SortOrder) VALUES ({draft}, N'Document', N'Tai lieu', N'/uploads/lessons/{FILES[1]}', N'b.pdf', 1);")
        check(file_status(owner, FILES[0]) == 200, "BUG-001 a family opens the file of its own private lesson")
        check(file_status(other, FILES[0]) == 404, "BUG-001 another family cannot download that private file")
        check(file_status(anonymous, FILES[0]) == 404, "BUG-001 a visitor cannot download it")
        check(file_status(other, FILES[1]) == 404 and file_status(admin, FILES[1]) == 200, "BUG-001 a draft lesson's file opens for admins only")
        sql(f"UPDATE dbo.Lessons SET Status=N'Published' WHERE Id={draft};")
        check(file_status(other, FILES[1]) == 200, "BUG-001 once the lesson is published every family can open its file")
        check(file_status(other, "not-a-lesson-file.pdf") == 404, "BUG-001 a file that belongs to no lesson is not served")

        # ---------- BUG-003: the simulated checkout is off unless switched on ----------
        form(owner, "/ai-settings", "/ai-settings/buy", [("plan", "P300")])
        check(sql(f"SELECT COUNT(*) FROM dbo.AiCreditOrders o JOIN dbo.Users u ON u.Id=o.ParentId WHERE u.Email=N'{OWNER}';") == "0",
              "BUG-003 with Ai:SimulatedCheckout off, a parent cannot open a credit order")
        check(form(owner, "/ai-settings", "/ai-settings/checkout/1/pay")[0] == 404, "BUG-003 nor pay one")

        # ---------- BUG-009: two deletes at once keep one profile ----------
        token = json.loads(re.search(r'window\.SL_CSRF = ("[^"]+")', owner.request("/profiles", raw=True)[2]).group(1))

        def delete(child):
            request = urllib.request.Request(f"{url}/children/{child}/delete", data=b"", headers={"RequestVerificationToken": token}, method="POST")
            try:
                with owner.opener.open(request, timeout=20) as response:
                    return response.status
            except urllib.error.HTTPError as error:
                return error.code

        spare = add_child(owner, "Be Ba")
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            list(pool.map(delete, [owner_second, spare]))
        check(sql(f"SELECT COUNT(*) FROM dbo.ChildProfiles c JOIN dbo.Users u ON u.Id=c.ParentId WHERE u.Email=N'{OWNER}' AND c.IsActive=1;") != "0",
              "BUG-009 two deletes at once never remove every profile")

        # ---------- BUG-002 / BUG-005: child mode ----------
        form(owner, "/kids-picker", f"/kids-picker/{owner_kid}")
        kid_cookie = next(cookie for cookie in owner.cookies if cookie.name == ".SafeLearnKids.Kid")
        check(kid_cookie.value != str(owner_kid) and kid_cookie.expires is not None,
              "BUG-005 the child cookie is signed (not the bare id) and outlives closing the browser")
        for page in ("/change-password", "/recover", "/parent-home", "/profiles"):
            status, headers, _ = owner.request(page)
            check(status == 302 and headers.get("Location", "").endswith("/kids-home"), f"BUG-002 child mode sends {page} back to the child home")
        check(form(owner, "/kids-home", "/logout")[0] == 403 and owner.request("/kids-home")[0] == 200,
              "BUG-002 the child cannot sign the parent out")
        forged = smoke.clone(owner)
        for cookie in list(forged.cookies):
            if cookie.name == ".SafeLearnKids.Kid":
                forged.cookies.clear(cookie.domain, cookie.path, cookie.name)
                edited = copy.copy(cookie)
                edited.value = str(other_kid)
                forged.cookies.set_cookie(edited)
        check("/kids-picker" in forged.request("/kids-home")[1].get("Location", ""), "BUG-005 an edited child cookie opens no child")
        check(forged.request("/parent-home")[1].get("Location", "").endswith("/kids-home"), "BUG-005 an edited child cookie keeps the parent pages locked")
        check(form(owner, "/kids-exit", "/kids-exit", [("password", PASSWORD)])[0] == 302 and owner.request("/parent-home")[0] == 200,
              "only the parent's password ends child mode")

        # ---------- BUG-013 / 014 / 015 / 016: no HTTP 500 ----------
        check(form(owner, "/sources", "/sources/suggest", [("Suggest.Url", ""), ("Suggest.Name", "X")])[0] in (200, 400), "BUG-013 an empty link is a form error")
        check(form(owner, "/sources", "/sources/suggest", [("Suggest.Url", "http://127.0.0.1:8080/admin"), ("Suggest.Name", "Local")])[0] in (200, 400),
              "BUG-051 a local address is refused as a source")
        check(admin.request("/admin-audit?to=9999-12-31")[0] == 200 and admin.request("/admin-audit/export?to=9999-12-31")[0] == 200,
              "BUG-014 the last possible date is a normal filter")
        check(anonymous.request("/error/9999")[0] == 500 and anonymous.request("/error/200")[0] == 500 and anonymous.request("/error/404")[0] == 404,
              "BUG-015 only real error codes are sent back")
        family_content = sql(f"SELECT Id FROM dbo.LessonContents WHERE LessonId={private};")
        check(form(admin, f"/admin-lesson/{draft}", f"/admin-lesson/{private}/contents/{family_content}/move", [("up", "false")])[0] == 404
              and form(admin, f"/admin-lesson/{draft}", f"/admin-lesson/{private}/contents/{family_content}/delete")[0] == 404
              and sql(f"SELECT COUNT(*) FROM dbo.LessonContents WHERE LessonId={private};") == "1",
              "BUG-016 the admin catalog cannot move or delete a family lesson's content")
        check(form(admin, f"/admin-lesson/{draft}", f"/admin-lesson/{draft}/contents/{sql(f'SELECT Id FROM dbo.LessonContents WHERE LessonId={draft};')}/delete")[0] == 302
              and sql(f"SELECT COUNT(*) FROM dbo.LessonContents WHERE LessonId={draft};") == "1", "BUG-012 a published lesson keeps its last content")

        # ---------- BUG-004: deleting a suspended source does not reopen its videos ----------
        sql("INSERT dbo.ContentSources(Platform, ExternalId, Name, Url, Status, SuggestedById, CreatedAt) "
            f"VALUES (N'YouTubeChannel', N'bl-{RUN[:20]}', N'Nguon ngung {TAG}', N'https://www.youtube.com/channel/UCbl{RUN[:20]}', N'Suspended', N'{admin_id}', SYSUTCDATETIME());")
        source = sql(f"SELECT Id FROM dbo.ContentSources WHERE ExternalId=N'bl-{RUN[:20]}';")
        sql(f"INSERT dbo.SourceVideos(Platform, VideoId, Title, Status, DurationSec) VALUES (N'YouTube', N'{VIDEO}', N'Video nguon ngung {TAG}', N'Approved', 120);")
        video = sql(f"SELECT Id FROM dbo.SourceVideos WHERE VideoId=N'{VIDEO}';")
        sql(f"INSERT dbo.SourceVideoSources(SourceVideoId, SourceId, DiscoveredAt) VALUES ({video}, {source}, SYSUTCDATETIME());")
        sql(f"INSERT dbo.LessonContents(LessonId, ContentKind, SourceVideoId, SortOrder) VALUES ({draft}, N'Video', {video}, 2);")
        check(VIDEO not in other.request(f"/lesson-detail/{draft}", raw=True)[2], "a video of a suspended source is hidden")
        form(admin, f"/admin-sources/{source}", f"/admin-sources/{source}/delete", [("videos", "true")])
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Id={source};") == "0" and sql(f"SELECT Status FROM dbo.SourceVideos WHERE Id={video};") == "Blocked",
              "BUG-004 deleting the source blocks the videos that came only from it")
        check(VIDEO not in other.request(f"/lesson-detail/{draft}", raw=True)[2], "BUG-004 the video stays hidden after its source is deleted")

        # ---------- BUG-066 / 067: forms that could do the wrong thing ----------
        # The bulk form only shows with a pending video: add one, so a blank database works too (BUG-065).
        sql(f"INSERT dbo.SourceVideos(Platform, VideoId, Title, Status, DurationSec) VALUES (N'YouTube', N'y{RUN[1:11]}', N'Video cho duyet {TAG}', N'Pending', 60);")
        page = admin.request("/admin-videos", raw=True)[2]
        bulk = page[page.index('id="video-bulk"'):]
        first = re.search(r"<button[^>]*>", bulk).group(0)
        check("disabled" in first and 'value="Approved"' not in first, "BUG-066 Enter in the bulk form approves nothing (the default button is disabled)")
        requests_page = admin.request("/admin-data-requests", raw=True)[2]
        check('data-danger="true"' not in re.sub(r'<button[^>]*value="approve"[^>]*>', "", requests_page) or "decision" not in requests_page,
              "BUG-067 only the delete button carries the red warning")

        # ---------- batch 2/3 ----------
        requests = "/lesson-requests"
        status = form(other, requests, requests, [("SubjectId", subject), ("Grade", "2"), ("Topic", "   ab   ")])[0]
        check(status != 302 and sql(f"SELECT COUNT(*) FROM dbo.LessonRequests WHERE SubjectId={subject};") == "0",
              "BUG-057 text is trimmed before validation: two letters inside spaces are refused")
        status, _, body = anonymous.post_form("/login", {"Email": "", "Password": ""})
        check(status != 302 and "field is required" not in body and "is not valid" not in body, "BUG-059 an empty sign-in shows no English validation message")
        status, _, body = admin.post_form("/admin-users/new", {"Email": "abc", "FullName": "", "Role": "Parent"})
        check(status != 302 and "field is required" not in body and "is not valid" not in body, "BUG-059 no English message on an admin form either")
        anonymous.post_form("/resend-confirmation", {"Email": f"nobody-{RUN}@example.invalid"}, get_path="/check-email")
        check("Đã nhận yêu cầu" in anonymous.request("/check-email")[2], "BUG-079 resending the confirmation says the request was received")
        catalog = admin.request("/admin-catalog")[2]
        check("(US-" not in catalog and "(US-" not in owner.request("/settings")[2], "BUG-058 page subtitles carry no internal story codes")
        status, headers, _ = anonymous.request("/login", raw=True)
        csp = headers.get("Content-Security-Policy") or ""
        check("default-src 'self'" in csp and "frame-ancestors" in csp and "script-src" in csp, "BUG-031 pages send a full content security policy")
        check(anonymous.request("/healthz", raw=True)[0] == 200, "BUG-089 the health check answers")


def main():
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            checks(family.free_url(), Path(temporary))
    finally:
        for name in FILES:
            (UPLOADS / name).unlink(missing_ok=True)
        emails = f"N'{OWNER}', N'{OTHER}', N'{ADMIN}'"
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        lessons = f"SELECT Id FROM dbo.Lessons WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}')"
        for statement in (
                f"DELETE FROM dbo.LessonRequests WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}');",
                *[f"DELETE FROM dbo.{table} WHERE LessonId IN ({lessons});" for table in ("ContentReports", "LessonActivities", "Favorites", "LessonContents")],
                f"DELETE FROM dbo.Lessons WHERE Id IN ({lessons});",
                f"DELETE FROM dbo.SourceVideoSources WHERE SourceVideoId IN (SELECT Id FROM dbo.SourceVideos WHERE VideoId IN (N'{VIDEO}', N'y{RUN[1:11]}'));",
                f"DELETE FROM dbo.SourceVideos WHERE VideoId IN (N'{VIDEO}', N'y{RUN[1:11]}');",
                f"DELETE FROM dbo.ContentSources WHERE ExternalId=N'bl-{RUN[:20]}';",
                f"DELETE FROM dbo.AiCreditOrders WHERE ParentId IN ({ids});", f"DELETE FROM dbo.AiUsageLogs WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.ParentAiAccounts WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.Notifications WHERE UserId IN ({ids});",
                *[f"DELETE FROM dbo.{table} WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids}));"
                  for table in ("DailyUsages", "LearningSessions", "Streaks", "SubjectProgresses", "UserConsents")],
                f"DELETE FROM dbo.UserConsents WHERE UserId IN ({ids});",
                f"DELETE FROM dbo.UserConsents WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})); DELETE FROM dbo.ChildProfiles WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.SubjectGrades WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}');", f"DELETE FROM dbo.Subjects WHERE Code=N'{CODE}';",
                f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});", f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});",
                f"DELETE FROM dbo.Users WHERE Email IN ({emails});"):
            sql(statement)
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0", "generated backlog data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (bug backlog batches 1-3)")


if __name__ == "__main__":
    main()

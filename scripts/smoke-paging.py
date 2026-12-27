"""Paging on real SQL: every list shows 10 rows a page with the shared pager (Views/Shared/_Pager.cshtml).

For each list the test seeds more than 10 rows, then checks the first page, the next and the last page,
out-of-range and malformed page numbers, that filters stay in the page links, and that two lists on one page
page independently. Totals are compared with SQL counts of the same rows. Build first. Removes everything it creates.
"""

import importlib.util
import os
from pathlib import Path
import re
import sys
import tempfile
import uuid


sys.dont_write_bytecode = True
for name in [name for name in os.environ if name.upper().startswith("AI__")]:
    del os.environ[name]
family_spec = importlib.util.spec_from_file_location("family_smoke", Path(__file__).with_name("smoke-family.py"))
family = importlib.util.module_from_spec(family_spec)
family_spec.loader.exec_module(family)
smoke = family.smoke
check, sql = smoke.check, smoke.sql
form, register, add_child = family.form, family.register, family.add_child

RUN = uuid.uuid4().hex
PARENT = f"sql-smoke-pg-parent-{RUN}@example.invalid"
OTHER = f"sql-smoke-pg-other-{RUN}@example.invalid"
ADMIN = f"sql-smoke-pg-admin-{RUN}@example.invalid"
family.PASSWORD = PASSWORD = f"PgTest1{RUN}"
CODE = f"PG{RUN[:8].upper()}"
family.KEY = CODE.lower()
P = f"PG{RUN[:6]}"


def nav(body, param="page"):
    found = re.search(r'<nav class="pager"[^>]*data-pager="%s"[^>]*>(.*?)</nav>' % re.escape(param), body, re.S)
    return found.group(1) if found else None


def shown(body, param="page"):
    """(first row, last row, total) from "Hiển thị 11–20 / 57", or None when the list has no pager."""
    found = nav(body, param)
    match = found and re.search(r"Hiển thị (\d+)–(\d+) / (\d+)", found)
    return tuple(int(value) for value in match.groups()) if match else None


def links(body, param="page"):
    return re.findall(r'href="([^"]+)"', nav(body, param) or "")


def current(body, param="page"):
    found = re.search(r'aria-current="page">(\d+)<', nav(body, param) or "")
    return int(found.group(1)) if found else None


def expect(total, page):
    """The (first, last, total) a correct pager shows for page `page` of `total` rows."""
    pages = max(1, -(-total // 10))
    page = min(max(page, 1), pages)
    return (0, 0, 0) if total == 0 else ((page - 1) * 10 + 1, min(total, page * 10), total)


def count(statement):
    return int(sql(f"SELECT COUNT(*) {statement};"))


def standard_list(client, path, total, label, param="page", extra=""):
    """First, second, last, past-the-end, zero, negative and malformed page numbers of one list."""
    sep = "&" if "?" in path else "?"
    body = client.request(f"{path}{sep}{extra}")[2] if extra else client.request(path)[2]
    check(shown(body, param) == expect(total, 1) and current(body, param) == 1, f"{label}: page 1 shows rows 1–10 of {total}")
    last = max(1, -(-total // 10))
    check(shown(client.request(f"{path}{sep}{param}=2")[2], param) == expect(total, 2), f"{label}: page 2 shows rows 11–{min(total, 20)}")
    check(shown(client.request(f"{path}{sep}{param}={last}")[2], param) == expect(total, last), f"{label}: the last page ({last}) shows the remaining rows")
    check(shown(client.request(f"{path}{sep}{param}=9999")[2], param) == expect(total, last), f"{label}: a page past the end lands on the last page")
    for bad in ("0", "-3", "abc"):
        status, _, page_body = client.request(f"{path}{sep}{param}={bad}")
        check(status == 200 and shown(page_body, param) == expect(total, 1), f"{label}: page={bad} lands on page 1")


def checks(url, directory):
    with smoke.running_app(url, directory, {"Ai__ApiKey": " "}):
        register(directory, url, PARENT, "Paging parent")
        register(directory, url, OTHER, "Paging other")
        register(directory, url, ADMIN, "Paging admin")
        parent_id, other_id, admin_id = (sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{email}';") for email in (PARENT, OTHER, ADMIN))
        sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{admin_id}';")
        sql(f"INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{admin_id}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{CODE}', N'Mon {P}', N'star', N'blue', 93, 1);")
        sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{CODE}' AND g.Level=2;")
        subject = sql(f"SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}';")
        grade = sql("SELECT Id FROM dbo.GradeLevels WHERE Level=2;")

        parent, other, admin = smoke.Client(url), smoke.Client(url), smoke.Client(url)
        for client, email in ((parent, PARENT), (other, OTHER), (admin, ADMIN)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")
        kid = add_child(parent, "Be Phan Trang")
        parent = smoke.Devices(parent)

        # ---------- seed: more than 10 rows in every list ----------
        def loop(n, statement):
            sql(f"DECLARE @i int = 1; WHILE @i <= {n} BEGIN {statement} SET @i += 1; END")

        # 13 published standard lessons (catalog, question bank, child search) and 11 questions on the first one.
        loop(13, "INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt, PublishedAt) "
                 f"VALUES ({subject}, {grade}, N'{P} bai ' + RIGHT('0' + CAST(@i AS nvarchar), 2), N'Reading', 5, @i, N'Published', N'{admin_id}', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());")
        first = sql(f"SELECT Id FROM dbo.Lessons WHERE Title=N'{P} bai 01';")
        loop(11, "INSERT dbo.Questions(LessonId, Text, QuestionType, Difficulty, Origin, Status, CreatedById, CreatedAt) "
                 f"VALUES ({first}, N'{P} cau ' + CAST(@i AS nvarchar), N'TrueFalse', 1, N'Manual', N'Published', N'{admin_id}', SYSUTCDATETIME());")
        # 11 suggested sources from the parent, 11 videos, 11 open reports from the child, 12 lesson activities.
        loop(11, "INSERT dbo.ContentSources(Platform, ExternalId, Name, Url, Status, SuggestedById, CreatedAt) "
                 f"VALUES (N'YouTubeChannel', N'{P}-src-' + CAST(@i AS nvarchar), N'{P} nguon ' + CAST(@i AS nvarchar), N'https://www.youtube.com/channel/UC{P}' + CAST(@i AS nvarchar), N'Suggested', N'{parent_id}', DATEADD(minute, @i, SYSUTCDATETIME()));")
        loop(11, "INSERT dbo.SourceVideos(Platform, VideoId, Title, Status) "
                 f"VALUES (N'YouTube', N'{P[:6]}v' + RIGHT('000' + CAST(@i AS nvarchar), 3), N'{P} video ' + CAST(@i AS nvarchar), N'Pending');")
        loop(11, f"INSERT dbo.ContentReports(ChildProfileId, LessonId, Reason, Status, CreatedAt) VALUES ({kid}, {first}, N'Wrong', N'Open', DATEADD(minute, @i, SYSUTCDATETIME()));")
        loop(12, "INSERT dbo.LessonActivities(ChildProfileId, LessonId, ProgressPercent, LastPositionSec, WatchSeconds, Status, StartedAt, UpdatedAt) "
                 f"SELECT {kid}, Id, 50, 0, 60, N'Started', SYSUTCDATETIME(), DATEADD(minute, @i, SYSUTCDATETIME()) FROM dbo.Lessons WHERE Title=N'{P} bai ' + RIGHT('0' + CAST(@i AS nvarchar), 2);")
        # 11 audit rows, so the audit log has a second page on a blank database too (BUG-065).
        loop(11, f"INSERT dbo.AuditLogs(ActorId, Action, EntityType, EntityId, CreatedAt) VALUES (N'{admin_id}', N'SmokePaging', N'Test', N'{P}', DATEADD(second, @i, SYSUTCDATETIME()));")
        loop(25, f"INSERT dbo.SearchLogs(ChildProfileId, Query, ResultCount, WasBlocked, CreatedAt) VALUES ({kid}, N'{P} tim ' + CAST(@i AS nvarchar), 1, 0, DATEADD(second, @i, SYSUTCDATETIME()));")
        # 11 shared family lessons waiting for review, 11 own lesson requests, 12 from another family.
        loop(11, "INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt, OwnerParentId, ShareStatus, SharedAt) "
                 f"VALUES ({subject}, {grade}, N'{P} gia dinh ' + CAST(@i AS nvarchar), N'Reading', 5, @i, N'Draft', N'{parent_id}', SYSUTCDATETIME(), DATEADD(minute, @i, SYSUTCDATETIME()), N'{parent_id}', N'Pending', SYSUTCDATETIME());")
        loop(11, f"INSERT dbo.LessonRequests(ParentId, SubjectId, GradeLevelId, Topic, Status, CreatedAt) VALUES (N'{parent_id}', {subject}, {grade}, N'{P} de xuat ' + CAST(@i AS nvarchar), N'Open', DATEADD(minute, @i, SYSUTCDATETIME()));")
        loop(12, f"INSERT dbo.LessonRequests(ParentId, SubjectId, GradeLevelId, Topic, Status, CreatedAt) VALUES (N'{other_id}', {subject}, {grade}, N'{P} khac ' + CAST(@i AS nvarchar), N'Open', DATEADD(minute, @i, SYSUTCDATETIME()));")
        # 23 notifications (13 unread), 11 data-deletion requests, 12 AI orders, 15 AI uses.
        loop(23, f"INSERT dbo.Notifications(UserId, NotificationType, Title, IsRead, CreatedAt) VALUES (N'{parent_id}', N'System', N'{P} thong bao ' + CAST(@i AS nvarchar), CASE WHEN @i <= 10 THEN 1 ELSE 0 END, DATEADD(second, @i, SYSUTCDATETIME()));")
        loop(11, f"INSERT dbo.DataRequests(ParentId, RequestType, Status, ChildName, RequestedAt) VALUES (N'{parent_id}', N'Delete', N'Pending', N'{P} be ' + CAST(@i AS nvarchar), DATEADD(minute, @i, SYSUTCDATETIME()));")
        sql(f"IF NOT EXISTS (SELECT 1 FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}') INSERT dbo.ParentAiAccounts(ParentId, Credits) VALUES (N'{parent_id}', 5);")
        loop(12, f"INSERT dbo.AiCreditOrders(ParentId, PlanCode, Credits, AmountVnd, Status, CreatedAt) VALUES (N'{parent_id}', N'P20', 20, 19000, N'Cancelled', DATEADD(minute, @i, SYSUTCDATETIME()));")
        loop(15, f"INSERT dbo.AiUsageLogs(ParentId, Feature, Source, Model, Succeeded, CreatedAt) VALUES (N'{parent_id}', N'QuestionSuggest', N'Offline', N'offline-rule-v1', 1, DATEADD(minute, @i, SYSUTCDATETIME()));")

        # ---------- the shared pager ----------
        body = admin.request(f"/admin-catalog?q={P}")[2]
        page_links = links(body)
        check(any(f"q={P}" in link and "page=2" in link for link in page_links), "PG-01 page links keep the filters (q) and change only the page")
        check('rel="next"' in nav(body) and 'aria-label="Trang cuối"' in nav(body) and 'rel="prev"' not in nav(body), "PG-02 page 1 has 'Sau' and 'Cuối' but no 'Trước'")
        body = admin.request(f"/admin-catalog?q={P}&page=2")[2]
        check('rel="prev"' in nav(body) and 'aria-label="Trang đầu"' in nav(body) and 'rel="next"' not in nav(body), "PG-03 the last page has 'Trước' and 'Đầu' but no 'Sau'")
        check(len(set(re.findall(rf"{P} bai \d\d", body))) == 3, "PG-04 page 2 lists exactly the 3 remaining rows")
        check(nav(admin.request(f"/admin-catalog?q={P}-khong-co")[2]) is None, "PG-05 an empty list shows no pager")
        check(shown(admin.request(f"/admin-catalog?q={P}%20bai%2001")[2]) == (1, 1, 1) and 'rel="next"' not in (nav(admin.request(f"/admin-catalog?q={P}%20bai%2001")[2]) or ""),
              "PG-06 one page of rows shows the count without page links")

        # ---------- admin lists ----------
        standard_list(admin, f"/admin-catalog?q={P}", 13, "PG-07 admin lessons")
        standard_list(admin, f"/admin-questions?q={P}", 13, "PG-08 question bank, lesson list", "lpage")
        body = admin.request(f"/admin-questions?q={P}&lesson={first}&lpage=2&page=2")[2]
        check(shown(body) == (11, 11, 11) and shown(body, "lpage") == (11, 13, 13) and "11 câu hỏi" in body,
              "PG-09 question bank: the questions of a lesson and the lesson list page independently; the heading counts all questions")
        check(all("lpage=2" in link and f"lesson={first}" in link for link in links(body)), "PG-10 question links keep the chosen lesson and the lesson-list page")
        standard_list(admin, f"/admin-curate?q={P}", 11, "PG-11 admin sources")
        standard_list(admin, f"/admin-videos?status=all&q={P}", 11, "PG-12 admin videos")
        reports = count("FROM dbo.ContentReports r LEFT JOIN dbo.Lessons l ON l.Id = r.LessonId "
                        "WHERE (r.LessonId IS NULL OR l.OwnerParentId IS NULL OR l.ShareStatus = N'Approved') AND r.Status IN (N'Open', N'InReview')")
        standard_list(admin, "/admin-reports?status=open", reports, "PG-13 admin content reports")
        standard_list(admin, "/admin-community?status=Pending", count("FROM dbo.Lessons WHERE OwnerParentId IS NOT NULL AND ShareStatus = N'Pending'"), "PG-14 community queue")
        standard_list(admin, "/admin-lesson-requests?status=Open", count("FROM dbo.LessonRequests WHERE Status = N'Open'"), "PG-15 admin lesson requests")
        standard_list(admin, "/admin-data-requests?status=open",
                      count("FROM dbo.DataRequests WHERE RequestType = N'Delete' AND Status IN (N'Pending', N'Processing')"), "PG-16 data deletion requests")
        users = count("FROM dbo.Users")
        body = admin.request("/admin-users")[2]
        check(shown(body) == expect(users, 1), f"PG-17 admin users: 10 a page of {users}")
        audits = shown(admin.request("/admin-audit")[2])
        check(audits is not None and audits[1] - audits[0] + 1 == min(10, audits[2]), "PG-18 admin audit log: 10 rows a page")

        # ---------- parent lists ----------
        notifications = count(f"FROM dbo.Notifications WHERE UserId = N'{parent_id}'")
        standard_list(parent, "/notifications", notifications, "PG-19 notifications")
        unread = count(f"FROM dbo.Notifications WHERE UserId = N'{parent_id}' AND IsRead = 0")
        body = parent.request("/notifications?unread=true")[2]
        check(shown(body) == expect(unread, 1) and all("unread=true" in link for link in links(body)), "PG-20 the 'unread only' filter stays when turning pages")
        standard_list(parent, "/family-lessons", count(f"FROM dbo.Lessons WHERE OwnerParentId = N'{parent_id}'"), "PG-21 family lessons")
        library = shown(parent.request("/library")[2])
        check(library is not None and library[1] - library[0] + 1 == min(10, library[2]), "PG-22 library: 10 lessons a page")

        history = f"/history?child={kid}"
        searches, reports_mine, lessons = (count(f"FROM dbo.{table} WHERE ChildProfileId = {kid}") for table in ("SearchLogs", "ContentReports", "LessonActivities"))
        standard_list(parent, history, searches, "PG-23 history: searches", "spage")
        standard_list(parent, history, reports_mine, "PG-24 history: content reports", "rpage")
        standard_list(parent, history, lessons, "PG-25 history: lessons", "lpage")
        body = parent.request(f"{history}&spage=3&rpage=2")[2]
        check(shown(body, "spage") == expect(searches, 3) and shown(body, "rpage") == expect(reports_mine, 2) and shown(body, "lpage") == expect(lessons, 1),
              "PG-26 history: each list keeps its own page")
        check(all("rpage=2" in link and f"child={kid}" in link and link.endswith("#searches") for link in links(body, "spage")),
              "PG-27 history: search page links keep the child, the other list's page and return to their list (#searches)")

        standard_list(parent, "/lesson-requests", 11, "PG-28 my lesson requests", "mpage")
        others = count(f"FROM dbo.LessonRequests WHERE ParentId <> N'{parent_id}' AND Status IN (N'Open', N'Planned')")
        standard_list(parent, "/lesson-requests", others, "PG-29 other families' requests", "opage")
        standard_list(parent, "/sources", 11, "PG-30 my source suggestions", "gpage")
        approved = count("FROM dbo.ContentSources WHERE Status = N'Approved'")
        body = parent.request("/sources")[2]
        check(shown(body) == expect(approved, 1) if approved else nav(body) is None, "PG-31 approved sources: 10 a page")
        standard_list(parent, "/ai-settings", 12, "PG-32 AI orders", "opage")
        standard_list(parent, "/ai-settings", 15, "PG-33 AI uses", "upage")
        body = parent.request("/ai-settings?opage=2&upage=2")[2]
        check(shown(body, "opage") == (11, 12, 12) and shown(body, "upage") == (11, 15, 15), "PG-34 AI page: orders and uses page independently")

        # ---------- child search ----------
        form(parent, "/kids-picker", f"/kids-picker/{kid}")
        logs = lambda: count(f"FROM dbo.SearchLogs WHERE ChildProfileId = {kid} AND Query = N'{P}'")
        body = parent.request(f"/kids-search?q={P}")[2]
        check(shown(body) == (1, 10, 13) and "13 bài phù hợp" in body, "PG-35 child search: 10 results a page, the count says all 13")
        body = parent.request(f"/kids-search?q={P}&page=2")[2]
        check(shown(body) == (11, 13, 13) and len(set(re.findall(rf"{P} bai \d\d", body))) == 3, "PG-36 child search: page 2 shows the other 3")
        check(logs() == 1 and sql(f"SELECT ResultCount FROM dbo.SearchLogs WHERE ChildProfileId = {kid} AND Query = N'{P}';") == "13",
              "PG-37 child search: turning pages is not logged as a new search, and the log keeps the full result count")


def main():
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            checks(family.free_url(), Path(temporary))
    finally:
        emails = f"N'{PARENT}', N'{OTHER}', N'{ADMIN}'"
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        lessons = f"SELECT Id FROM dbo.Lessons WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}')"
        for statement in (
                f"DELETE FROM dbo.AiUsageLogs WHERE ParentId IN ({ids});", f"DELETE FROM dbo.AiCreditOrders WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.ParentAiAccounts WHERE ParentId IN ({ids});", f"DELETE FROM dbo.DataRequests WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.LessonRequests WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.QuestionOptions WHERE QuestionId IN (SELECT Id FROM dbo.Questions WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.Questions WHERE LessonId IN ({lessons});",
                *[f"DELETE FROM dbo.{table} WHERE LessonId IN ({lessons});" for table in ("ContentReports", "LessonActivities", "Favorites", "LessonContents")],
                f"DELETE FROM dbo.Lessons WHERE Id IN ({lessons});",
                f"DELETE FROM dbo.ContentSources WHERE ExternalId LIKE N'{P}-src-%';", f"DELETE FROM dbo.SourceVideos WHERE Title LIKE N'{P} video %';",
                f"DELETE FROM dbo.Notifications WHERE UserId IN ({ids});",
                *[f"DELETE FROM dbo.{table} WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids}));"
                  for table in ("SearchLogs", "ContentReports", "DailyUsages", "LearningSessions", "Streaks", "SubjectProgresses")],
                f"DELETE FROM dbo.UserConsents WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})); DELETE FROM dbo.ChildProfiles WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.SubjectGrades WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}');", f"DELETE FROM dbo.Subjects WHERE Code=N'{CODE}';",
                f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});", f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});",
                f"DELETE FROM dbo.Users WHERE Email IN ({emails});"):
            sql(statement)
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0" and sql(f"SELECT COUNT(*) FROM dbo.Subjects WHERE Code=N'{CODE}';") == "0",
              "generated paging data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (paging: 10 rows a page on every list)")


if __name__ == "__main__":
    main()

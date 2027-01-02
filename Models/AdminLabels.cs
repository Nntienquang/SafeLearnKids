namespace SafeLearnKids.Web.Models;

// Vietnamese names for codes the database keeps (roles, audit actions, sign-in reasons). Only the display changes: forms,
// filters, CSV files and the audit log go on using the codes. A code not listed here is shown as it is (FIX-17).
public static class AdminLabels
{
    public static string Role(string? role) => role switch
    {
        "Parent" => "Phụ huynh",
        "Admin" => "Quản trị viên",
        _ => role ?? ""
    };

    public static string Roles(IEnumerable<string> roles) => string.Join(", ", roles.Select(Role));

    public static string LoginReason(string? reason) => reason switch
    {
        "InvalidCredentials" => "Sai thông tin đăng nhập",
        "LockedOut" => "Đang tạm khóa",
        "EmailNotConfirmed" => "Chưa xác minh email",
        "Disabled" => "Tài khoản bị khóa",
        _ => "Không thành công"
    };

    private static readonly Dictionary<string, string> Actions = new()
    {
        ["LockUser"] = "Khóa tài khoản", ["UnlockUser"] = "Mở khóa tài khoản", ["ChangeRole"] = "Đổi vai trò", ["CreateUser"] = "Tạo tài khoản",
        ["UpdateUser"] = "Sửa thông tin", ["DeleteUser"] = "Xóa tài khoản", ["ExportUsers"] = "Xuất danh sách tài khoản", ["ChangeAvatar"] = "Đổi ảnh đại diện",
        ["RemoveAvatar"] = "Gỡ ảnh đại diện", ["ResendConfirmation"] = "Gửi lại email xác minh", ["SendPasswordReset"] = "Gửi email đặt lại mật khẩu",
        ["PasswordChanged"] = "Đổi mật khẩu", ["ParentPinChanged"] = "Đổi PIN phụ huynh",
        ["ChildPinSet"] = "Đặt PIN cho bé", ["ChildPinChanged"] = "Đổi PIN của bé", ["ChildPinRemoved"] = "Gỡ PIN của bé",
        ["ChildConsentAccepted"] = "Đồng ý xử lý dữ liệu của bé", ["ChildConsentRevoked"] = "Rút đồng ý dữ liệu của bé",
        ["ChildDataExport"] = "Xuất dữ liệu của bé", ["ChildDataDeleteRequested"] = "Yêu cầu xóa dữ liệu của bé",
        ["ChildDataDeleted"] = "Đã xóa dữ liệu của bé", ["ChildDataDeleteRejected"] = "Từ chối xóa dữ liệu của bé",
        ["CreateSubject"] = "Thêm môn học", ["UpdateSubject"] = "Sửa môn học", ["DeleteSubject"] = "Xóa môn học",
        ["CreateLesson"] = "Tạo bài học", ["UpdateLesson"] = "Sửa bài học", ["DeleteLesson"] = "Xóa bài học", ["SetLessonStatus"] = "Đổi trạng thái bài học",
        ["AddLessonContent"] = "Thêm nội dung bài học", ["RemoveLessonContent"] = "Gỡ nội dung bài học", ["AddVideoCheckpoint"] = "Đặt câu hỏi vào video",
        ["RemoveVideoCheckpoint"] = "Gỡ câu hỏi khỏi video",
        ["CommunityApprove"] = "Duyệt bài chia sẻ", ["CommunityReject"] = "Từ chối bài chia sẻ", ["CommunityWithdraw"] = "Rút bài chia sẻ",
        ["FamilyLessonCreate"] = "Tạo bài gia đình", ["FamilyLessonUpdate"] = "Sửa bài gia đình", ["FamilyLessonDelete"] = "Xóa bài gia đình",
        ["FamilyLessonArchive"] = "Lưu trữ bài gia đình", ["FamilyLessonShare"] = "Gửi chia sẻ bài gia đình", ["FamilyLessonUnshare"] = "Ngừng chia sẻ bài gia đình",
        ["FamilyLessonAddContent"] = "Thêm nội dung bài gia đình", ["LessonRequestCreate"] = "Đề xuất bài mới", ["LessonRequestHandle"] = "Xử lý đề xuất bài",
        ["CreateSource"] = "Thêm nguồn", ["SuggestSource"] = "Đề xuất nguồn", ["UpdateSource"] = "Sửa nguồn", ["DeleteSource"] = "Xóa nguồn",
        ["DeleteSourceVideos"] = "Xóa video chờ duyệt của nguồn", ["SetSourceStatus"] = "Đổi trạng thái nguồn", ["SyncSource"] = "Đồng bộ nguồn",
        ["SyncApprovedSources"] = "Đồng bộ các nguồn đã duyệt", ["AssessSource"] = "Đánh giá nguồn", ["AddVideo"] = "Thêm video", ["DeleteVideo"] = "Xóa video",
        ["SetVideoStatus"] = "Đổi trạng thái video", ["BulkVideoStatus"] = "Đổi trạng thái nhiều video",
        ["QuestionCreate"] = "Tạo câu hỏi", ["QuestionUpdate"] = "Sửa câu hỏi", ["QuestionDelete"] = "Xóa câu hỏi", ["QuestionStatus"] = "Đổi trạng thái câu hỏi",
        ["QuestionReject"] = "Từ chối câu hỏi", ["QuestionSuggest"] = "AI gợi ý câu hỏi", ["DraftKidExplanation"] = "AI soạn lời giải thích",
        ["QuizCreate"] = "Tạo bài tập", ["QuizUpdate"] = "Sửa bài tập", ["QuizDelete"] = "Xóa bài tập",
        ["BadgeCreate"] = "Tạo huy hiệu", ["BadgeUpdate"] = "Sửa huy hiệu", ["BadgeDelete"] = "Xóa huy hiệu",
        ["PathCreate"] = "Tạo lộ trình", ["PathUpdate"] = "Sửa lộ trình", ["PathDelete"] = "Xóa lộ trình",
        ["HandleReport"] = "Xử lý báo cáo nội dung", ["SaveAiKey"] = "Lưu key AI", ["DeleteAiKey"] = "Xóa key AI", ["PayAiCredits"] = "Mua lượt AI"
    };

    public static string Action(string action) => Actions.GetValueOrDefault(action, action);

    // Role changes store the role code as their detail.
    public static string? Detail(string action, string? detail) => action is "ChangeRole" or "CreateUser" or "DeleteUser" && detail is not null
        ? Roles(detail.Split(", ")) : detail;

    public static string Entity(string type) => type switch
    {
        "User" => "Tài khoản",
        "UserSetting" => "Cài đặt",
        "ChildProfile" => "Hồ sơ bé",
        "Subject" => "Môn học",
        "Lesson" => "Bài học",
        "LessonRequest" => "Đề xuất bài",
        "ContentSource" => "Nguồn",
        "SourceVideo" => "Video",
        "Question" => "Câu hỏi",
        "Quiz" => "Bài tập",
        "Badge" => "Huy hiệu",
        "LearningPath" => "Lộ trình",
        "ContentReport" => "Báo cáo nội dung",
        "DataRequest" => "Yêu cầu dữ liệu",
        "ParentAi" => "Trợ lý AI",
        "AiCreditOrder" => "Đơn mua lượt AI",
        _ => type
    };

    public static string BadgeIcon(string icon) => icon switch
    {
        "trophy" => "Cúp",
        "star" => "Ngôi sao",
        "flame" => "Ngọn lửa",
        "book" => "Quyển sách",
        "target" => "Mục tiêu",
        "clock" => "Đồng hồ",
        "zap" => "Tia chớp",
        "smile" => "Mặt cười",
        "grad" => "Mũ tốt nghiệp",
        "heart" => "Trái tim",
        "calc" => "Máy tính",
        "flask" => "Bình thí nghiệm",
        _ => icon
    };
}

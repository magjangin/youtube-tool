namespace youtube_tool.Services;

/// <summary>
/// 화면에 보일 오류 문구. 응답 시간 초과도 .NET에서는 "취소됨" 예외로 오므로, 사용자가 누른 취소와 구분해 알린다.
/// 취소를 잡는 곳은 <c>when (토큰.IsCancellationRequested)</c>를 붙이고, 나머지는 일반 오류로 흘려 이 문구를 쓴다.
/// </summary>
internal static class ErrorText
{
    public static string Of(System.Exception ex) => ex is System.OperationCanceledException
        ? "서버가 제때 응답하지 않았습니다(시간 초과). 잠시 뒤 다시 시도하세요."
        : ex.Message;
}

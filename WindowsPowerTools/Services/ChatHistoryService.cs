using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WindowsPowerTools.Services
{
    /// <summary>一条历史记录（对应一个 json 文件）。</summary>
    public sealed class ChatHistoryEntry
    {
        /// <summary>文件完整路径。</summary>
        public string Path { get; init; } = string.Empty;

        /// <summary>文件名（不含目录）。</summary>
        public string FileName { get; init; } = string.Empty;

        /// <summary>首条用户提问，作为标题展示。</summary>
        public string Title { get; init; } = string.Empty;

        /// <summary>创建时间（yyyy-MM-dd HH:mm）。</summary>
        public string Time { get; init; } = string.Empty;

        /// <summary>列表中显示的一行文本。</summary>
        public string Display => $"{Time}  {Title}";
    }

    /// <summary>历史中的一条 Agent 步骤（搜索 / 命令 / 文件修改）。</summary>
    public sealed class ChatHistoryStep
    {
        public string Kind { get; set; } = "command";

        public string Header { get; set; } = string.Empty;

        public string Output { get; set; } = string.Empty;

        public bool Success { get; set; }

        public List<ChatHistoryDiff> Diff { get; set; } = new();
    }

    /// <summary>历史中的一行 Diff。</summary>
    public sealed class ChatHistoryDiff
    {
        public string Text { get; set; } = string.Empty;

        public int Kind { get; set; }
    }

    /// <summary>历史中的一轮对话（助手消息包含思考与工具调用）。</summary>
    public sealed class ChatHistoryTurn
    {
        public string Role { get; set; } = "user";

        public string Content { get; set; } = string.Empty;

        public string Reasoning { get; set; } = string.Empty;

        public List<ChatHistoryStep> Steps { get; set; } = new();

        /// <summary>show_user 告知用户的关键进度。</summary>
        public List<string> Notes { get; set; } = new();

        /// <summary>本轮任务用时（秒）。</summary>
        public double DurationSeconds { get; set; }

        /// <summary>本轮 Agent 任务尚未完成：下次打开对话时仍显示「继续任务」。</summary>
        public bool NeedsContinue { get; set; }

        /// <summary>不向用户展示这条助手消息的直接输出正文（仅 Agent 任务使用，正文仍保留给模型上下文）。</summary>
        public bool HideContent { get; set; }

        /// <summary>本轮任务全部完成时的计划快照：全部完成后浮窗收起，计划显示在任务展开框内容最上面。</summary>
        public List<AiPlanItem> CompletedPlan { get; set; } = new();

        /// <summary>这一轮对话自己的计划（每轮独立保存，供下一轮 get_last_plan 查询或拷贝）。</summary>
        public List<AiPlanItem> Plan { get; set; } = new();
    }

    /// <summary>
    /// 一次上下文压缩生成的上下文记录。只追加新记录，不修改之前的记录；
    /// 对话文件里的 CurrentContextId 指向当前使用的那一条。
    /// </summary>
    public sealed class ChatHistoryContext
    {
        public int Id { get; set; }

        /// <summary>压缩前正在使用的上下文 Id，0 表示最原始的完整对话。</summary>
        public int ParentId { get; set; }

        public string Created { get; set; } = string.Empty;

        /// <summary>对 CoveredTurns 之前的对话生成的摘要。</summary>
        public string Summary { get; set; } = string.Empty;

        /// <summary>已被摘要覆盖的对话轮数（对应 Turns 的下标）。</summary>
        public int CoveredTurns { get; set; }
    }

    /// <summary>JSON 历史文件结构。</summary>
    internal sealed class ChatHistoryDocument
    {
        public string Title { get; set; } = string.Empty;

        public string Created { get; set; } = string.Empty;

        public List<ChatHistoryTurn> Turns { get; set; } = new();

        /// <summary>所有压缩上下文（旧的保留，只追加新的）。</summary>
        public List<ChatHistoryContext> Contexts { get; set; } = new();

        /// <summary>当前使用的上下文 Id；0 表示未压缩。</summary>
        public int CurrentContextId { get; set; }

        /// <summary>当前对话的任务计划（继续任务时也要接着用）。</summary>
        public List<AiPlanItem> Plan { get; set; } = new();

        /// <summary>最后一个未完成任务的 Agent 状态（完成后清空）。</summary>
        public AiAgentState? AgentState { get; set; }

        /// <summary>
        /// 历史文件头部记录的当前分片文件名（与根文件同目录）。读取时直接跳到它，
        /// 不需要从第一个分片一路回溯。
        /// </summary>
        public string CurrentChunk { get; set; } = string.Empty;

        /// <summary>该历史已创建的全部分片文件名（按创建顺序追加）。</summary>
        public List<string> Chunks { get; set; } = new();
    }

    /// <summary>
    /// AI 问答历史：每次对话保存为一个 JSON 文件，文件引用记录在配置文件里
    /// （<see cref="AppSettings.ChatHistoryFiles"/>，相对配置目录的路径）。
    /// 旧版 Markdown 历史仍可读取。
    /// </summary>
    internal static class ChatHistoryService
    {
        private const string FolderName = "History";
        private const long MaxFileBytes = 80L * 1024 * 1024;
        private const string UserMarker = "<!-- WPT:user -->";
        private const string AssistantMarker = "<!-- WPT:assistant -->";
        private const string ThinkingMarker = "<!-- WPT:thinking -->";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>历史记录目录（配置目录下的 History）。</summary>
        public static string DirectoryPath => Path.Combine(AppSettings.ConfigDirectory, FolderName);

        /// <summary>新建一个历史文件并写入配置引用，返回完整路径。</summary>
        public static string Begin(string title)
        {
            string directory = DirectoryPath;
            Directory.CreateDirectory(directory);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string path = Path.Combine(directory, $"chat-{stamp}.json");
            for (int index = 2; File.Exists(path); index++)
            {
                path = Path.Combine(directory, $"chat-{stamp}-{index}.json");
            }

            var document = new ChatHistoryDocument
            {
                Title = Trim(title),
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            };

            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(document, JsonOptions), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                AppLog.Error("创建对话历史文件失败", ex);
                return string.Empty;
            }

            AppSettings.AddChatHistoryFile(Path.Combine(FolderName, Path.GetFileName(path)));
            AppLog.Operation($"AI 问答：新建历史 {Path.GetFileName(path)}（{Trim(title)}）");
            return path;
        }

        /// <summary>
        /// 保存当前完整对话。活动文件超过 80MB 时创建新的 xxx.chuckN.json 分片，
        /// 并在根历史文件里写入跳转状态和分片列表。
        /// </summary>
        public static void Save(
            string path,
            IReadOnlyList<ChatHistoryTurn> turns,
            IReadOnlyList<AiPlanItem>? plan = null,
            IReadOnlyList<ChatHistoryContext>? contexts = null,
            int currentContextId = 0,
            AiAgentState? agentState = null)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            try
            {
                string directory = Path.GetDirectoryName(path) ?? string.Empty;
                ChatHistoryDocument? root = ReadDocument(path);
                ChatHistoryDocument document = root ?? new ChatHistoryDocument
                {
                    Title = turns.FirstOrDefault(turn => turn.Role == "user")?.Content ?? string.Empty,
                    Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                };

                string activePath = path;
                if (root is not null && !string.IsNullOrEmpty(root.CurrentChunk))
                {
                    string chunkPath = Path.Combine(directory, root.CurrentChunk);
                    ChatHistoryDocument? chunk = ReadDocument(chunkPath);
                    if (chunk is not null)
                    {
                        document = chunk;
                        activePath = chunkPath;
                    }
                }

                if (root is not null && !string.IsNullOrEmpty(root.Title))
                {
                    document.Title = root.Title;
                }

                if (string.IsNullOrEmpty(document.Created))
                {
                    document.Created = root?.Created ?? DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                }

                document.Turns = new List<ChatHistoryTurn>(turns);
                if (plan is not null)
                {
                    document.Plan = new List<AiPlanItem>(plan);
                }

                if (contexts is not null)
                {
                    document.Contexts = new List<ChatHistoryContext>(contexts);
                    document.CurrentContextId = currentContextId;
                }

                document.AgentState = agentState;
                // 跳转状态只放在根文件里，分片文件本身不带
                document.CurrentChunk = string.Empty;
                document.Chunks = new List<string>();
                if (string.IsNullOrEmpty(document.Title))
                {
                    document.Title = Trim(turns.FirstOrDefault(turn => turn.Role == "user")?.Content ?? string.Empty);
                }

                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
                long existingBytes = File.Exists(activePath) ? new FileInfo(activePath).Length : 0;

                // 根文件超限时总是切到新分片（兼容升级前就已经很大的旧历史）；
                // 分片只在跨越 80MB 时换新；单个快照本身就超过 80MB 时继续用同一个新分片，避免每次保存都新建文件
                if (bytes.LongLength > MaxFileBytes
                    && (activePath == path || existingBytes <= MaxFileBytes))
                {
                    var header = new ChatHistoryDocument
                    {
                        Title = document.Title,
                        Created = document.Created,
                        Chunks = root is not null && root.Chunks is not null
                            ? new List<string>(root.Chunks)
                            : new List<string>(),
                    };

                    string stem = Path.GetFileNameWithoutExtension(path);
                    int index = header.Chunks.Count + 1;
                    string chunkName;
                    do
                    {
                        chunkName = $"{stem}.chuck{index}.json";
                        index++;
                    }
                    while (File.Exists(Path.Combine(directory, chunkName)));

                    File.WriteAllBytes(Path.Combine(directory, chunkName), bytes);
                    header.Chunks.Add(chunkName);
                    header.CurrentChunk = chunkName;
                    File.WriteAllText(
                        path, JsonSerializer.Serialize(header, JsonOptions), Encoding.UTF8);
                }
                else
                {
                    File.WriteAllBytes(activePath, bytes);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("写入对话历史失败", ex);
            }
        }

        /// <summary>按配置中的引用顺序（最新的在前）列出历史文件。</summary>
        public static IReadOnlyList<ChatHistoryEntry> List()
        {
            var entries = new List<ChatHistoryEntry>();

            foreach (string relative in AppSettings.ChatHistoryFiles)
            {
                string path = Path.Combine(AppSettings.ConfigDirectory, relative);
                if (!File.Exists(path))
                {
                    continue;
                }

                ChatHistoryDocument? document = ReadDocument(path);
                entries.Add(new ChatHistoryEntry
                {
                    Path = path,
                    FileName = Path.GetFileName(path),
                    Title = document is not null
                        ? (string.IsNullOrWhiteSpace(document.Title)
                            ? ReadTitleFromTurns(document)
                            : document.Title)
                        : ReadLegacyTitle(path),
                    Time = ReadTime(path, Path.GetFileNameWithoutExtension(path), document),
                });
            }

            return entries;
        }

        /// <summary>读取历史文件，还原成对话记录（含搜索 / 工具调用步骤）。</summary>
        public static List<ChatHistoryTurn> Load(string path)
        {
            return LoadDocument(path)?.Turns ?? new List<ChatHistoryTurn>();
        }

        /// <summary>读取根历史文件并跟随跳转状态打开当前分片，返回完整数据。</summary>
        public static ChatHistoryDocument? LoadDocument(string path)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                return new ChatHistoryDocument { Turns = LoadLegacyMarkdown(path) };
            }

            try
            {
                ChatHistoryDocument? root = ReadDocument(path);
                if (root is null)
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(root.CurrentChunk))
                {
                    string chunkPath = Path.Combine(
                        Path.GetDirectoryName(path) ?? string.Empty, root.CurrentChunk);
                    ChatHistoryDocument? chunk = ReadDocument(chunkPath);
                    if (chunk is not null)
                    {
                        return chunk;
                    }

                    AppLog.Error($"读取对话历史分片失败：{root.CurrentChunk}，退回根文件内容");
                }

                return root;
            }
            catch (Exception ex)
            {
                AppLog.Error("读取对话历史失败", ex);
                return null;
            }
        }

        /// <summary>删除一条历史：删除文件并移除配置里的引用。</summary>
        public static void Delete(string path)
        {
            ChatHistoryDocument? root = ReadDocument(path);
            try
            {
                if (root is not null)
                {
                    string directory = Path.GetDirectoryName(path) ?? string.Empty;
                    foreach (string chunkName in root.Chunks ?? new List<string>())
                    {
                        string chunkPath = Path.Combine(directory, chunkName);
                        if (File.Exists(chunkPath))
                        {
                            File.Delete(chunkPath);
                        }
                    }
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("删除对话历史文件失败", ex);
            }

            AppSettings.RemoveChatHistoryFile(Path.Combine(FolderName, Path.GetFileName(path)));
            AppLog.Operation($"AI 问答：删除历史 {Path.GetFileName(path)}");
        }

        private static ChatHistoryDocument? ReadDocument(string path)
        {
            try
            {
                string text = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{'))
                {
                    return null;
                }

                return JsonSerializer.Deserialize<ChatHistoryDocument>(text, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private static string ReadTitleFromTurns(ChatHistoryDocument document)
        {
            ChatHistoryTurn? user = document.Turns.FirstOrDefault(turn => turn.Role == "user");
            return Trim(user?.Content ?? string.Empty);
        }

        private static string ReadTime(
            string path, string fileNameWithoutExtension, ChatHistoryDocument? document)
        {
            string name = fileNameWithoutExtension;
            if (name.StartsWith("chat-", StringComparison.Ordinal))
            {
                name = name[5..];
            }

            // 兼容 chat-yyyyMMdd-HHmmss 与 chat-yyyyMMdd-HHmmss-2
            if (name.Length >= 15
                && DateTime.TryParseExact(
                    name[..15],
                    "yyyyMMdd-HHmmss",
                    null,
                    System.Globalization.DateTimeStyles.None,
                    out DateTime parsed))
            {
                return parsed.ToString("yyyy-MM-dd HH:mm");
            }

            if (!string.IsNullOrWhiteSpace(document?.Created))
            {
                return document.Created;
            }

            try
            {
                return File.GetCreationTime(path).ToString("yyyy-MM-dd HH:mm");
            }
            catch
            {
                return string.Empty;
            }
        }

        // ------------------------------------------------------------------
        // 旧版 Markdown 历史兼容
        // ------------------------------------------------------------------

        private static List<ChatHistoryTurn> LoadLegacyMarkdown(string path)
        {
            var turns = new List<ChatHistoryTurn>();
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                AppLog.Error("读取对话历史失败", ex);
                return turns;
            }

            string role = string.Empty;
            var buffer = new StringBuilder();

            void Flush()
            {
                string content = buffer.ToString().Trim();
                buffer.Clear();

                if (content.Length == 0)
                {
                    return;
                }

                if (role == "thinking")
                {
                    if (turns.Count > 0 && turns[^1].Role == "assistant")
                    {
                        turns[^1].Reasoning = content;
                    }

                    return;
                }

                if (role.Length > 0)
                {
                    turns.Add(new ChatHistoryTurn { Role = role, Content = content });
                }
            }

            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');

                if (trimmed == UserMarker)
                {
                    Flush();
                    role = "user";
                    continue;
                }

                if (trimmed == AssistantMarker)
                {
                    Flush();
                    role = "assistant";
                    continue;
                }

                if (trimmed == ThinkingMarker)
                {
                    Flush();
                    role = "thinking";
                    continue;
                }

                if (role.Length > 0)
                {
                    buffer.AppendLine(trimmed);
                }
            }

            Flush();
            return turns;
        }

        private static string ReadLegacyTitle(string path)
        {
            try
            {
                bool inUser = false;
                foreach (string line in File.ReadLines(path))
                {
                    if (line.TrimEnd() == UserMarker)
                    {
                        inUser = true;
                        continue;
                    }

                    if (!inUser)
                    {
                        continue;
                    }

                    string text = line.Trim();
                    if (text.Length > 0)
                    {
                        return Trim(text);
                    }
                }
            }
            catch
            {
                // 读取失败时退化为文件名
            }

            return Path.GetFileNameWithoutExtension(path);
        }

        private static string Trim(string text)
        {
            string line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return line.Length <= 40 ? line : line[..40] + "…";
        }
    }
}

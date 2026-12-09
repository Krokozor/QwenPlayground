using System.Text.Json.Nodes;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.MetaInfo;

namespace QwenPlayground.Core.Templates;

public static class QwenOutputParser
{
    // Токены/разметка — из QwenSpecialTokens и дескриптора формата (единый источник):
    // литералы токенов в исходник не пишем (парсер чата съедает их при редактировании файлов).
    // Мышление всегда включено: think-блок ищется всегда, параметра thinkingOpened нет.
    // format: маркеры think/tool_call берутся из дескриптора (Qwen3.8 — спец-токены,
    // Qwen4 — plain-text теги). По умолчанию Qwen3.8 (обратная совместимость).
    public static ChatMessage ParseAssistant(string raw, ChatFormat? format = null)
    {
        format ??= ChatFormat.Default;
        var text = raw;

        var imEndIndex = text.IndexOf(QwenSpecialTokens.ImEnd, StringComparison.Ordinal);
        if (imEndIndex >= 0)
        {
            text = text[..imEndIndex];
        }

        string? reasoning = null;
        var thinkingClosed = false;
        var thinkIndex = text.IndexOf(format.ThinkClose, StringComparison.Ordinal);
        if (thinkIndex >= 0)
        {
            reasoning = text[..thinkIndex].Trim();
            text = text[(thinkIndex + format.ThinkClose.Length)..];
            thinkingClosed = true;
        }
        else
        {
            // Низкие кванты: модель путает закрывающий тег state-префилла с think-close и
            // выдаёт tool_call без think-close. Если вывод оканчивается tool_call-end,
            // мысль явно была (всё до первого tool_call): вставляем think-close перед
            // первым tool_call и перепарсиваем исправленный текст.
            var firstCall = text.IndexOf(format.ToolCallOpen, StringComparison.Ordinal);
            if (firstCall >= 0
                && text.EndsWith(format.ToolCallClose, StringComparison.Ordinal))
            {
                text = text[..firstCall] + format.ThinkClose + "\n\n" + text[firstCall..];
                return ParseAssistant(text, format);
            }
            reasoning = text.Trim();
            text = string.Empty;
        }

        // State-блок, который шаблон вставляет при рендере, — не мысли модели,
        // а снапшот статуса. Извлекаем в message.StateBlock, чтобы он персистировался
        // с сообщением и рендерился в истории.
        var (stateBlock, rest) = StateBlock.SplitLeading(reasoning);
        // Срезаем ведущие </state> (галлюцинация «дозакрытия» state-блока, который
        // приложение уже закрыло), чтобы они не улетали в контекст и не подкармливали
        // повторение. Срез только у начала — см. StateBlock.StripLeadingClose.
        rest = StateBlock.StripLeadingClose(rest);
        reasoning = rest.Length == 0 ? null : rest;

        var toolCalls = new List<ToolCall>();
        // Позиция первого ЗАКРЫТОГО tool_call-маркера: контент обрезается по ней только
        // если блок реально распарсен в вызов. Незакрытый блок (обрыв стрима посреди
        // tool_call) не должен выбрасывать весь текст после маркера — это был бы
        // «ответ без ответа»: и вызовов нет, и content пуст.
        var contentEnd = -1;
        var searchFrom = 0;

        while (true)
        {
            var open = text.IndexOf(format.ToolCallOpen, searchFrom, StringComparison.Ordinal);
            if (open < 0)
            {
                break;
            }
            var innerStart = open + format.ToolCallOpen.Length;
            var close = text.IndexOf(format.ToolCallClose, innerStart, StringComparison.Ordinal);
            if (close < 0)
            {
                break;
            }
            if (TryParseFunction(text[innerStart..close], out var call))
            {
                if (contentEnd < 0)
                {
                    contentEnd = open;
                }
                toolCalls.Add(call);
            }
            searchFrom = close + format.ToolCallClose.Length;
        }

        return new ChatMessage
        {
            Role = ChatRole.Assistant,
            Content = text[..(contentEnd >= 0 ? contentEnd : text.Length)].Trim(),
            Reasoning = reasoning,
            StateBlock = stateBlock,
            ThinkingClosed = thinkingClosed,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null
        };
    }

    private static bool TryParseFunction(string block, out ToolCall call)
    {
        call = null!;

        var start = block.IndexOf(QwenSpecialTokens.FunctionStartPrefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }
        start += QwenSpecialTokens.FunctionStartPrefix.Length;

        var nameEnd = block.IndexOf('>', start);
        if (nameEnd < 0)
        {
            return false;
        }
        var name = block[start..nameEnd];

        var arguments = new JsonObject();
        var cursor = nameEnd + 1;

        while (true)
        {
            var paramStart = block.IndexOf(QwenSpecialTokens.ParameterStartPrefix, cursor, StringComparison.Ordinal);
            if (paramStart < 0)
            {
                break;
            }
            paramStart += QwenSpecialTokens.ParameterStartPrefix.Length;

            var paramNameEnd = block.IndexOf('>', paramStart);
            if (paramNameEnd < 0)
            {
                break;
            }
            var paramName = block[paramStart..paramNameEnd];

            var paramClose = block.IndexOf(QwenSpecialTokens.ParameterEnd, paramNameEnd, StringComparison.Ordinal);
            if (paramClose < 0)
            {
                break;
            }

            var value = block[(paramNameEnd + 1)..paramClose];
            if (value.StartsWith('\n'))
            {
                value = value[1..];
            }
            if (value.EndsWith('\n'))
            {
                value = value[..^1];
            }

            arguments[paramName] = value;
            cursor = paramClose + QwenSpecialTokens.ParameterEnd.Length;
        }

        call = new ToolCall { Name = name, Arguments = arguments };
        return true;
    }

}
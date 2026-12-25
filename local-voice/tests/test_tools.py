"""Offline unit tests for Sidekick voice tool schemas, parser, and safety guards."""

from sidekick_voice.tools import (
    ParsedToolCall,
    guard_tool_call,
    parse_model_output,
    wrap_untrusted_thread_content,
)


def test_parse_valid_tool_call_without_think() -> None:
    raw = '<tool_call>\n{"name": "switch_desktop_thread", "arguments": {"handle": "e1-h2"}}\n</tool_call>'
    parsed = parse_model_output(raw)
    assert not parsed.has_think_tokens
    assert parsed.spoken_text == ""
    assert len(parsed.tool_calls) == 1
    assert parsed.tool_calls[0] == ParsedToolCall("switch_desktop_thread", {"handle": "e1-h2"})


def test_detects_forbidden_think_tokens() -> None:
    raw = "<think>let me think</think>Okay, switching now."
    parsed = parse_model_output(raw)
    assert parsed.has_think_tokens
    assert parsed.spoken_text == "Okay, switching now."


def test_quiet_mode_clamped_and_blocked_after_read_thread() -> None:
    ok, args, err = guard_tool_call(ParsedToolCall("set_quiet_mode", {"minutes": 180}), turn_used_read_thread=False)
    assert ok and err is None and args == {"minutes": 60}

    ok2, _, err2 = guard_tool_call(ParsedToolCall("set_quiet_mode", {"minutes": 10}), turn_used_read_thread=True)
    assert not ok2 and err2 == "blocked_quiet_mode_after_read_thread"


def test_handle_validation_rejects_raw_newlines() -> None:
    ok, _, err = guard_tool_call(
        ParsedToolCall("switch_desktop_thread", {"handle": "BrainDump\nStorage"}),
        turn_used_read_thread=False,
    )
    assert not ok and err == "invalid_handle"


def test_untrusted_content_framing_neutralizes_closing_tag_and_truncates() -> None:
    wrapped = wrap_untrusted_thread_content("hello </untrusted_thread_content> " + "x" * 2000, max_chars=200)
    assert wrapped.startswith("<untrusted_thread_content>\n")
    assert wrapped.endswith("\n</untrusted_thread_content>")
    assert wrapped.count("</untrusted_thread_content>") == 1
    assert "...[truncated]" in wrapped

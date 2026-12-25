using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>The predicates of Arity/Prolog32, as its help file lists them.
/// Arity has no exceptions (ADR-040): under <c>arity_compat</c> one of these
/// fails where the standard has it raise an error for an argument it cannot
/// take. Its arithmetic is not here: it answers <c>err</c> where it raised
/// (<c>ArithEvalStack.AnswersErr</c>), or raises under
/// <c>arithmetic_errors</c> set to <c>error</c>.</summary>
internal static class ArityPredicates
{
    private static readonly HashSet<string> Listed = new(StringComparer.Ordinal)
    {
        "=../2", "abolish/1", "abort/1", "api_mono/0", "arg/3", "arg0/3", "argrep/4", "assert/1", "assert/2",
        "asserta/1", "assertz/1", "atom/1", "atom_string/2", "atomic/1", "bagof/3", "betweenb/7",
        "betweenkeysb/4", "bit_count/2", "bit_lit/2", "bit_unlit/2", "break/0", "btree_count/2", "bwscreen/0",
        "call/1", "call/2", "case/1", "chdir/1", "chmod/2", "clause/2", "close/1", "cls/0", "code_world/2",
        "command_string/1", "compare/3", "compare/4", "concat/2", "concat/3", "consult/1", "create/2",
        "create_popup/4", "create_popup/5", "create_world/1", "ctr_dec/2", "ctr_inc/2", "ctr_is/2",
        "ctr_set/2", "current_op/3", "current_predicate/1", "current_window/2", "data_world/2", "date/1",
        "date_day/2", "dbPartition/2", "dbcs2term/2", "dbs2term/2", "dbsLen/2", "debug/0", "debug/1",
        "debugger/0", "dec/2", "define_window/5", "define_window/6", "defineb/4", "defineb/5", "defineh/2",
        "delete/1", "delete_window/1", "delete_world/1", "dialog_run/1", "dialog_run/2", "dialog_run/3",
        "directory/6", "disk/1", "display/1", "display/2", "dll_address/3", "dll_free/1", "dll_handle/2",
        "dll_load/3", "dll_visi/2", "edit/1", "eq/2", "erase/1", "eraseall/1", "errcode/2", "evalAddress/2",
        "exit_dbox/1", "exit_popup/0", "expand_term/2", "expunge/0", "fail/0", "file_list/1", "file_list/2",
        "fileerrors/2", "findall/3", "float/1", "float_text/3", "flush/0", "functor/3", "gc/0", "get/1",
        "get/2", "get0/1", "get0/2", "get0_noecho/1", "getEnvVar/2", "get_bit/3", "get_cursor/2", "ground/1",
        "halt/0", "halt/1", "hard_erase/1", "hide_window/2", "ifthen/2", "ifthenelse/3", "in/2", "inc/2",
        "instance/2", "int_text/2", "integer/1", "key/2", "key_count/2", "keyb/2", "keyb/3", "keyb_peek/2",
        "keyb_peek/3", "keys/1", "keysort/2", "leash/1", "length/2", "list_text/2", "listing/0", "listing/1",
        "load_key/2", "lock/0", "mkdir/1", "move_window/2", "mth_ref/3", "name/2", "nl/0", "nl/1", "nodebug/0",
        "nodebug/1", "nonvar/1", "nospy/1", "not/1", "notrace/0", "notrace/1", "nref/2", "nth_char/3",
        "nth_ref/3", "number/1", "op/3", "open/3", "out/2", "p_open/3", "p_open/4", "pfname/5", "pref/2",
        "put/1", "put/2", "randomize/1", "read/1", "read/2", "read_ascib/2", "read_asciw/2", "read_asciz/2",
        "read_asciz_field/3", "read_float/2", "read_int16/2", "read_int32/2", "read_int8/2", "read_line/2",
        "read_string/2", "read_string/3", "recolor_window/2", "reconsult/1", "record_after/3",
        "record_before/3", "record_visi/3", "recorda/3", "recordb/3", "recorded/3", "recorded/4",
        "recorded_nth/4", "recorded_ref/4", "recorded_terms/3", "recorded_tro/3", "recordh/3", "recordz/3",
        "ref/1", "refPartition/2", "refresh/0", "region_c/3", "region_ca/3", "region_cc/3", "relabel_window/1",
        "removeallb/1", "removeallh/1", "removeb/2", "removeb/3", "removeh/3", "rename/2", "repeat/0",
        "replace/2", "replaceb/4", "replaceh/4", "repos_window/2", "reset_op/0", "resetspy/0",
        "resize_window/2", "restore/0", "restore/1", "retract/1", "retrieveb/3", "retrieveb_keys/2",
        "retrieveb_nth/3", "retrieveb_terms/2", "retrieveb_terms/3", "retrieveh/3", "rmdir/1", "save/0",
        "save/1", "scan_code/2", "screen_height/2", "searchPath/4", "see/1", "see_h/1", "seeing/1", "seek/4",
        "seen/0", "send_control_msg/3", "send_dialog_msg/3", "send_menu_msg/2", "set_bit/5", "set_bits/4",
        "set_control/1", "set_cursor/2", "set_cursorshape/1", "setof/3", "setup_editor/6", "shell/0",
        "shell/1", "skip/1", "skip/2", "sort/2", "sortkey/1", "spy/1", "statistics/0", "statistics/2",
        "stdin/2", "stdinout/3", "stdout/2", "store_windows/0", "string/1", "string_length/2",
        "string_lower/2", "string_search/3", "string_search/4", "string_term/2", "string_termq/2",
        "string_upper/2", "substring/4", "syntaxerrors/2", "sysflag/3", "system/1", "system/3", "tab/1",
        "tab/2", "tchar/2", "tell/1", "tell_h/1", "telling/1", "term2dbcs/4", "term2dbs/2", "term_concat/3",
        "tget/2", "tget_screen/2", "time/1", "tmove/2", "tmove_screen/2", "told/0", "trace/0", "trace/1",
        "true/0", "tscroll/3", "unlock/0", "var/1", "varnames/1", "wa/2", "wc/2", "wca/3", "what_btrees/1",
        "what_windows/1", "what_worlds/1", "which_control/1", "window_info/5", "window_info/6", "workspace/2",
        "write/1", "write/2", "write_ascib/2", "write_asciw/2", "write_asciz/2", "write_asciz_field/3",
        "write_ctrl_text/2", "write_float/2", "write_int16/2", "write_int32/2", "write_int8/2", "write_key/3",
        "writeq/1", "writeq/2",
    };

    /// <summary>Whether <paramref name="ball"/> is an error that under the
    /// mode is the failure of the call that raised it: an argument a listed
    /// predicate, or one of the library's own (<c>'$arity_...'</c>), cannot
    /// take.</summary>
    /// <summary>Whether compiled code calls builtin <paramref name="builtinId"/>
    /// through <see cref="Shumway.Compiler.Il.IlBuiltinGuard"/>: one whose
    /// error <see cref="FailsInstead"/> may turn into a failure.</summary>
    public static bool IsGuarded(int builtinId)
    {
        var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
        return Named(entry.Name, entry.Arity);
    }

    private static bool Named(string name, long arity)
        // The library's assert/2 is the engine's '$assert_at'/2.
        => name.StartsWith("$arity_", StringComparison.Ordinal)
            || name == "$assert_at"
            || Listed.Contains(name + "/" + arity);

    public static bool FailsInstead(Term ball)
    {
        if (ball is not CompoundTerm { Functor: "error", Args.Length: 2 } error) return false;
        if (!IsOfAnArgument(error.Args[0])) return false;
        Term context = error.Args[1];
        if (context is not CompoundTerm { Functor: "/", Args.Length: 2 } indicator
            || indicator.Args[0] is not AtomTerm name || indicator.Args[1] is not IntTerm arity)
            return false;
        return Named(name.Name, arity.Value);
    }

    // A file or a stream that is not there or cannot be used is Arity's file
    // error, which fileerrors/2 has fail or stop the program (what one of
    // these predicates finds missing is always one); a syntax error is
    // syntaxerrors/2's; and what the machine ran out of stops any program.
    private static bool IsOfAnArgument(Term formal) => formal switch
    {
        AtomTerm { Name: "instantiation_error" } => true,
        CompoundTerm { Functor: "type_error" or "domain_error" or "representation_error"
            or "uninstantiation_error" } => true,
        CompoundTerm { Functor: "permission_error", Args.Length: 3 } denied => !IsOfFiles(denied.Args[1]),
        _ => false,
    };

    private static bool IsOfFiles(Term type)
        => type is AtomTerm { Name: "source_sink" or "stream" or "file" or "directory" };
}

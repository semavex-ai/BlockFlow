CREATE OR REPLACE FUNCTION public.prevent_history_modifications()
RETURNS trigger AS $$
BEGIN
    RAISE EXCEPTION 'History table is immutable — updates and deletes are not allowed.';
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION public.prevent_block_modifications()
RETURNS trigger AS $$
BEGIN
    RAISE EXCEPTION 'Updates on blocks are not allowed.';
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION public.create_history_trigger_if_not_exists(table_schema text, table_name text)
RETURNS void AS $$
DECLARE
    trigger_name text := 'prevent_update_delete_' || table_name || '_history';
    history_table text := table_schema || '."' || table_name || '_history"';
    trigger_exists boolean;
BEGIN
    SELECT EXISTS (
        SELECT 1
        FROM pg_trigger
        WHERE tgname = trigger_name
    ) INTO trigger_exists;

    IF NOT trigger_exists THEN
        EXECUTE format('
            CREATE TRIGGER %I
            BEFORE UPDATE OR DELETE ON %s
            FOR EACH ROW
            EXECUTE FUNCTION public.prevent_history_modifications();',
            trigger_name, history_table
        );
    END IF;
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION public.create_block_trigger_if_not_exists(table_schema text, table_name text)
RETURNS void AS $$
DECLARE
    trigger_name text := 'prevent_update_delete_' || table_name;
    blk_table text := table_schema || '."' || table_name || '"';
    trigger_exists boolean;
BEGIN
    SELECT EXISTS (
        SELECT 1
        FROM pg_trigger
        WHERE tgname = trigger_name
    ) INTO trigger_exists;

    IF NOT trigger_exists THEN
        EXECUTE format('
            CREATE TRIGGER %I
            BEFORE UPDATE ON %s
            FOR EACH ROW
            EXECUTE FUNCTION public.prevent_block_modifications();',
            trigger_name, blk_table
        );
    END IF;
END;
$$ LANGUAGE plpgsql;

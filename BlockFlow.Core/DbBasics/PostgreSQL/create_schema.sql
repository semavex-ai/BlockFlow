do
$$
begin
	if not exists (SELECT 1 FROM pg_catalog.pg_namespace where nspname = '[DEFAULT_SCHEMA]') then
		create schema "[DEFAULT_SCHEMA]";
	end if;
end
$$;
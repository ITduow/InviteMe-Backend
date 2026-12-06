SELECT jsonb_pretty(jsonb_build_object(
  'database', current_database(),
  'server_version', version(),
  'extracted_at', now(),
  'schemas', (
    SELECT jsonb_agg(nspname ORDER BY nspname)
    FROM pg_namespace
    WHERE nspname NOT LIKE 'pg_%' AND nspname <> 'information_schema' AND nspname <> 'public'
  ),
  'tables', (
    SELECT jsonb_agg(t_obj ORDER BY t_obj->>'schema', t_obj->>'name')
    FROM (
      SELECT jsonb_build_object(
        'schema', n.nspname,
        'name', c.relname,
        'kind', CASE c.relkind WHEN 'r' THEN 'BASE TABLE' WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' ELSE c.relkind::text END,
        'columns', COALESCE((
          SELECT jsonb_agg(jsonb_build_object(
            'ordinal', a.attnum,
            'name', a.attname,
            'type', format_type(a.atttypid, a.atttypmod),
            'not_null', a.attnotnull,
            'default', pg_get_expr(ad.adbin, ad.adrelid)
          ) ORDER BY a.attnum)
          FROM pg_attribute a
          LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
          WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
        ), '[]'::jsonb),
        'primary_key', (
          SELECT jsonb_build_object(
            'name', con.conname,
            'columns', (
              SELECT jsonb_agg(att.attname ORDER BY gs.i)
              FROM generate_subscripts(con.conkey, 1) AS gs(i)
              JOIN pg_attribute att ON att.attrelid = con.conrelid AND att.attnum = con.conkey[gs.i]
            )
          )
          FROM pg_constraint con
          WHERE con.conrelid = c.oid AND con.contype = 'p'
        ),
        'foreign_keys', COALESCE((
          SELECT jsonb_agg(jsonb_build_object(
            'name', con.conname,
            'source_columns', (
              SELECT jsonb_agg(att.attname ORDER BY gs.i)
              FROM generate_subscripts(con.conkey, 1) AS gs(i)
              JOIN pg_attribute att ON att.attrelid = con.conrelid AND att.attnum = con.conkey[gs.i]
            ),
            'target_schema', tn.nspname,
            'target_table', tc.relname,
            'target_columns', (
              SELECT jsonb_agg(tatt.attname ORDER BY gs.i)
              FROM generate_subscripts(con.confkey, 1) AS gs(i)
              JOIN pg_attribute tatt ON tatt.attrelid = con.confrelid AND tatt.attnum = con.confkey[gs.i]
            ),
            'delete_rule', CASE con.confdeltype
              WHEN 'a' THEN 'NO ACTION'
              WHEN 'r' THEN 'RESTRICT'
              WHEN 'c' THEN 'CASCADE'
              WHEN 'n' THEN 'SET NULL'
              WHEN 'd' THEN 'SET DEFAULT'
              ELSE con.confdeltype::text END,
            'update_rule', CASE con.confupdtype
              WHEN 'a' THEN 'NO ACTION'
              WHEN 'r' THEN 'RESTRICT'
              WHEN 'c' THEN 'CASCADE'
              WHEN 'n' THEN 'SET NULL'
              WHEN 'd' THEN 'SET DEFAULT'
              ELSE con.confupdtype::text END
          ) ORDER BY con.conname)
          FROM pg_constraint con
          JOIN pg_class tc ON tc.oid = con.confrelid
          JOIN pg_namespace tn ON tn.oid = tc.relnamespace
          WHERE con.conrelid = c.oid AND con.contype = 'f'
        ), '[]'::jsonb),
        'unique_constraints', COALESCE((
          SELECT jsonb_agg(jsonb_build_object(
            'name', con.conname,
            'columns', (
              SELECT jsonb_agg(att.attname ORDER BY gs.i)
              FROM generate_subscripts(con.conkey, 1) AS gs(i)
              JOIN pg_attribute att ON att.attrelid = con.conrelid AND att.attnum = con.conkey[gs.i]
            )
          ) ORDER BY con.conname)
          FROM pg_constraint con
          WHERE con.conrelid = c.oid AND con.contype = 'u'
        ), '[]'::jsonb),
        'check_constraints', COALESCE((
          SELECT jsonb_agg(jsonb_build_object(
            'name', con.conname,
            'definition', pg_get_constraintdef(con.oid)
          ) ORDER BY con.conname)
          FROM pg_constraint con
          WHERE con.conrelid = c.oid AND con.contype = 'c'
        ), '[]'::jsonb),
        'indexes', COALESCE((
          SELECT jsonb_agg(jsonb_build_object(
            'name', ic.relname,
            'unique', idx.indisunique,
            'primary', idx.indisprimary,
            'definition', pg_get_indexdef(idx.indexrelid)
          ) ORDER BY ic.relname)
          FROM pg_index idx
          JOIN pg_class ic ON ic.oid = idx.indexrelid
          WHERE idx.indrelid = c.oid
        ), '[]'::jsonb),
        'triggers', COALESCE((
          SELECT jsonb_agg(jsonb_build_object(
            'name', trg.tgname,
            'definition', pg_get_triggerdef(trg.oid)
          ) ORDER BY trg.tgname)
          FROM pg_trigger trg
          WHERE trg.tgrelid = c.oid AND NOT trg.tgisinternal
        ), '[]'::jsonb)
      ) AS t_obj
      FROM pg_class c
      JOIN pg_namespace n ON n.oid = c.relnamespace
      WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
        AND c.relkind IN ('r', 'v', 'm')
    ) sub
  ),
  'functions', COALESCE((
    SELECT jsonb_agg(jsonb_build_object(
      'schema', n.nspname,
      'name', p.proname,
      'arguments', pg_get_function_identity_arguments(p.oid)
    ) ORDER BY n.nspname, p.proname)
    FROM pg_proc p
    JOIN pg_namespace n ON n.oid = p.pronamespace
    WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'public')
  ), '[]'::jsonb),
  'applied_migrations', COALESCE((
    SELECT jsonb_agg("MigrationId" ORDER BY "MigrationId")
    FROM inviteme."__EFMigrationsHistory"
  ), '[]'::jsonb)
));

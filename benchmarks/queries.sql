-- Where the database spent its time since the counters were last reset.
select calls,
       round(mean_exec_time::numeric, 1) as mean_ms,
       round(total_exec_time::numeric) as total_ms,
       rows / calls as rows_each,
       (shared_blks_hit + shared_blks_read) / calls as pages_each,
       left(regexp_replace(query, '\s+', ' ', 'g'), 150) as query
from pg_stat_statements
where query !~* 'pg_stat|vacuum' and calls > 1
order by total_exec_time desc
limit 15;

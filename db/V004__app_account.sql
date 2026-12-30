-- Patina · 存储架构契约 v1.9 · V004 应用账号与权限
-- 执行账号：管理员
-- 执行前把 __TL_APP_PASSWORD__ 替换为实际密码；该密码只写入应用的本地配置文件。

CREATE USER 'tl_app'@'%' IDENTIFIED BY '__TL_APP_PASSWORD__';

-- 用户：用户名、创建时间不可写（列级授权）
GRANT SELECT,
      INSERT (username, display_name, password_hash, role, is_active, updated_by),
      UPDATE (display_name, password_hash, role, is_active, updated_by)
                             ON tldb.app_user           TO 'tl_app'@'%';
GRANT SELECT, INSERT, UPDATE ON tldb.attribute_def      TO 'tl_app'@'%';
GRANT SELECT, INSERT, UPDATE ON tldb.tag                TO 'tl_app'@'%';
GRANT SELECT, INSERT         ON tldb.item_change        TO 'tl_app'@'%';
GRANT SELECT, INSERT         ON tldb.work_order         TO 'tl_app'@'%';
GRANT SELECT, INSERT         ON tldb.attachment         TO 'tl_app'@'%';

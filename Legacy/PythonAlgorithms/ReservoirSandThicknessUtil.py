"""储层砂体厚度预测算法。

用途：根据地震属性或测井相关特征预测砂体厚度。
类型：回归预测。
核心模型：BRT/GBRT 回归，配合 MinMaxScaler。
输出：砂体厚度预测结果和 MAPE 指标。
"""

import os
import uuid
from typing import List

import joblib
import numpy as np
import pandas as pd
from sklearn.ensemble import GradientBoostingRegressor
from sklearn.metrics import mean_absolute_error
from sklearn.model_selection import  train_test_split
from sklearn.preprocessing import MinMaxScaler
from .support import KldException, ModelService, get_config, kld

class ReservoirSandThickness(object):
    def __init__(self,user_id):
        self.user_id = user_id
        self.x_scaler_suffix='_x_scaler'
        self.y_scaler_suffix='_y_scaler'
        self.test_size=0.25

    def train(self,df_train,df_validation,model_entity,model_info):
        self.model_name = f'{self.user_id}_RST_{uuid.uuid4()}'
        self.x_scaler_name = f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name = f'{self.model_name}{self.y_scaler_suffix}'
        x_train = df_train.iloc[:, :-1].values # 测试数据保留第0列
        # x = df_train.iloc[:, 1:-1].values # 正式数据第0列为深度，不保留
        y_train = df_train.iloc[:, -1].values.reshape(-1)

        x_validataion=df_validation.iloc[:, :-1].values
        y_validataion=df_validation.iloc[:, -1].values.reshape(-1)

        # 对训练集和测试集进行数据预处理——归一化
        x_scaler = MinMaxScaler()
        x_scaler.fit(x_train)
        X_train_scaled = x_scaler.transform(x_train)
        x_validation_scaled = x_scaler.transform(x_validataion)
        n = 4
        # 训练BRT回归模型
        regressor = GradientBoostingRegressor(n_estimators=200, random_state=42, learning_rate=0.01, max_depth=2)
        regressor.fit(X_train_scaled, y_train)

        # 预测

        # y_pred_train = regressor.predict(X_train_scaled)
        y_pred = regressor.predict(x_validation_scaled)

        test_mape = mean_absolute_error(y_validataion, y_pred) / np.mean(y_validataion)  # 将MAPE转换为百分比形式
        print('测试集MAPE:', test_mape)

        x_validate = df_validation.iloc[:, :-1].values  # 测试数据保留第0列
        # x = df_train.iloc[:, 1:-1].values # 正式数据第0列为深度，不保留
        y_validate = df_validation.iloc[:, -1].values.reshape(-1)
        x_validate_scaled = x_scaler.transform(x_validate)
        y_validate_pred = regressor.predict(x_validate_scaled)
        validation_mape = mean_absolute_error(y_validate, y_validate_pred) / np.mean(y_validate)  # 将MAPE转换为百分比形式
        print('测试集MAPE:', validation_mape)



        model_entity.model_code = self.model_name
        model_entity.evaluation_metric="mape"
        model_entity.score = validation_mape

        cfg=get_config()

        x_scaler_path = f'{cfg.model.path}/{self.x_scaler_name}'
        os.makedirs(os.path.dirname(x_scaler_path), exist_ok=True)
        joblib.dump(x_scaler, x_scaler_path)

        model_path = f'{cfg.model.path}/{self.model_name}.joblib'

        joblib.dump(regressor, model_path)

        ModelService.create(model_entity, model_info)

        return model_entity.id, validation_mape

    def predict(self, id, df):
        model_entity = ModelService.query_by_id(id)

        if model_entity is None:
            e = KldException("模型对象不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e
        model_id = model_entity.model_code
        self.model_name = model_id
        self.x_scaler_name = f'{self.model_name}{self.x_scaler_suffix}'
        # self.y_scaler_name=f'{self.model_name}{self.y_scaler_suffix}'

        cfg=get_config()

        model_path = os.path.join(cfg.model.path, f'{self.model_name}.joblib')
        if not os.path.exists(model_path):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e
        x_scaler_id = f'{cfg.model.path}/{self.x_scaler_name}'
        if not os.path.exists(x_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        # y_scaler_id=f'{config.get_model_path()}/{self.y_scaler_name}'
        # if not os.path.exists(y_scaler_id):
        #     e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
        #     raise e

        x_scaler_fit = joblib.load(x_scaler_id)
        # y_scaler_fit = joblib.load(y_scaler_id)
        model = joblib.load(model_path)
        # todo 测试数据不保留第0列
        x_dataset_data = x_scaler_fit.transform(df)

        #todo 正式数据保留第0列，其为深度
        # x_dataset_data = x_scaler_fit.transform(df.iloc[:, 1:])

        y_pred = model.predict(x_dataset_data)
        # y_result=y_scaler_fit.inverse_transform(y_pred)
        df_result = pd.DataFrame(y_pred, columns=[model_entity.target_logging])


        return df_result


